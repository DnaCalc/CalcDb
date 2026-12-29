using CalcDb.Format;
using CalcDb.Foundation.Diagnostics;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values.Scalar;

namespace CalcDb.Isam;

/// <summary>Why a cursor read or positioning failed (mapped to DAO numbers by the object layer).</summary>
public enum CursorFailure
{
    /// <summary>No current row (BOF, EOF or empty): DAO 3021.</summary>
    NoCurrentRecord,

    /// <summary>The bookmark does not name a live row of this cursor: DAO 3159.</summary>
    InvalidBookmark,

    /// <summary>The field is not a column of this table.</summary>
    UnknownField,

    /// <summary>A storage or format failure while binding the row (the traversal failure carries the predicate).</summary>
    Storage,

    /// <summary>An assigned position outside the recordset (PercentPosition): DAO 3001.</summary>
    OutOfRange,

    /// <summary>The current row was deleted (own table-type Delete or external Delete): DAO 3167.</summary>
    DeletedRecord,

    /// <summary>A state whose answer ACE has not been asked yet; the caller names it instead of guessing.</summary>
    NotObserved,
}

/// <summary>A field read: an owned native value, or the failure with its detail. A value type (task 6p9q).</summary>
public readonly record struct FieldResult(NativeValue Value, CursorFailure? Failure, string? Detail = null)
{
    public bool Succeeded => Failure is null && Value.Kind != NativeKind.Failed;

    /// <summary>The result of a decoded value: a failed value is a storage failure with its predicate.</summary>
    public static FieldResult Of(NativeValue value) => value.Kind == NativeKind.Failed ? new FieldResult(value, CursorFailure.Storage, value.Failure) : new FieldResult(value, null);
}

/// <summary>
/// A Text or Memo field read for direct construction of its final form (D-STRING-1, task n7mw): when
/// <see cref="HasText"/>, the checked encoded bytes with their measured shape, borrowed until the cursor moves (from the
/// row's held page for Text, from the assembled long value for Memo). Otherwise <see cref="Result"/> is the value
/// (Null) or the failure, exactly as <see cref="IRecordCursor.Read"/> gives it.
/// </summary>
public readonly ref struct TextFieldRead
{
    public TextFieldRead(FieldResult result)
    {
        Result = result;
    }

    public TextFieldRead(ReadOnlySpan<byte> encoded, TextShape shape)
    {
        Result = new FieldResult(new NativeValue(NativeKind.Text), null);
        Encoded = encoded;
        Shape = shape;
        HasText = true;
    }

    public FieldResult Result { get; }

    public bool HasText { get; }

    public ReadOnlySpan<byte> Encoded { get; }

    public TextShape Shape { get; }

    /// <summary>Writes the text's units into <paramref name="dest"/>, whose length is <see cref="TextShape.Units"/>.</summary>
    public void DecodeInto(Span<char> dest) => TextCodec.DecodeInto(Encoded, dest, allowCompressed: Shape.Compressed);
}

/// <summary>
/// A native read cursor over one table (II-07 §§2–4): position, movement, count, bookmarks and lazy field reads. The
/// table-type cursor and the populated dynaset/snapshot cursor are its two policies.
/// </summary>
public interface IRecordCursor : IDisposable
{
    TableDefinition Table { get; }

    bool Bof { get; }

    bool Eof { get; }

    bool NoMatch { get; }

    long RecordCount { get; }

    MoveOutcome MoveFirst();

    MoveOutcome MoveLast();

    MoveOutcome MoveNext();

    MoveOutcome MovePrevious();

    MoveOutcome Move(long rows);

    byte[]? GetBookmark(out CursorFailure? failure);

    CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark);

    FieldResult Read(ColumnDescriptor column);

    /// <summary>A Text or Memo field borrowed for direct construction (D-STRING-1); other columns read as <see cref="Read"/>.</summary>
    TextFieldRead ReadText(ColumnDescriptor column);
}

/// <summary>The root of a native cursor's current row (II-07 §2: the identity an edit captures), or null with no current row.</summary>
public interface IRowPositioned
{
    RowId? CurrentRow { get; }
}

/// <summary>Notifies a cursor when its own Delete or AddNew publishes so its position, count and keyset stay coherent (CUR-POS, CUR-ID).</summary>
public interface IMutableCursor
{
    /// <summary>The current row was deleted by this cursor.</summary>
    void OnRowDeleted();

    /// <summary>A new row was inserted and published; returns its keyset ordinal on a populated cursor when appended, else null.</summary>
    int? OnRowInserted(RowId row);

    /// <summary>The current row was updated by this cursor (II-07 §16: stays current at its new index key).</summary>
    void OnRowUpdated() { }
}

/// <summary>
/// The current row of a cursor, bound lazily on the first field read after a move and released on the next move
/// (II-07 §4). Field values are owned copies, so they survive movement and Close (T-ISAM-04). Shared by both cursor
/// policies, with the bookmark validation they share. A row binds over the current images, or under a registered read
/// view when a snapshot reads the values it fixed at an earlier serial (<see cref="SnapshotValues"/>). Over a Workspace's
/// overlay (<see cref="PageSource"/>) it reads the Workspace's own unpublished rows (task rf2n).
/// </summary>
internal sealed class RowBinding : IDisposable
{
    private PageSource _source;
    private readonly FormatDescriptor _d;
    private readonly TableDefinition _table;
    private readonly SourceHold _hold;
    private readonly SourceHold? _sharedHold;
    private SourceHold? _mapHold;
    private SourceHold? _bitmapHold;
    private RowView? _bound;
    private long _boundSharedGeneration;
    private ulong _boundSerial;
    private ReadView? _boundView;
    private PrivateOverlay? _boundOverlay;
    private ImageId? _boundRoot;
    private ImageId? _boundData;
    private RowLocator _boundOwnedMapLocator;
    private ImageId? _boundOwnedMap;
    private uint _boundBitmapPage;
    private ImageId? _boundBitmap;
    private uint _ownedCheckPage;
    private ulong _ownedCheckSerial;
    private PrivateOverlay? _ownedCheckOverlay;
    private RowLocator _ownedCheckMapLocator;
    private ImageId? _ownedCheckMapImage;
    private uint _ownedCheckBitmapPage;
    private ImageId? _ownedCheckBitmapImage;
    private bool _ownedCheckResult;

    // Where the bound row's Text fields lie once read (D-STRING-1 bounded scratch, task n7mw): one entry per column,
    // allocated once per binding, valid while its generation is the binding's. A repeated read borrows the bytes
    // again without locating and checking them again; it still builds its result directly from them.
    private TextLocation[]? _texts;
    private long _generation = 1; // never 0, the generation of an empty entry
    private bool _queryTextRoundTrip;

    private readonly record struct TextLocation(long Generation, Range At, TextShape Shape);

    public RowBinding(PageSource source, FormatDescriptor d, TableDefinition table, SourceHold? sharedHold = null)
    {
        _source = source;
        _d = d;
        _table = table;
        _hold = new SourceHold(source);
        _sharedHold = sharedHold;
    }

    /// <summary>Whether SQL query text round-trip applies to uncompressed Text columns starting with <c>FF FE</c>.</summary>
    public bool QueryTextRoundTrip
    {
        get => _queryTextRoundTrip;
        set
        {
            if (_queryTextRoundTrip != value)
            {
                _queryTextRoundTrip = value;
                Unbind();
            }
        }
    }

    /// <summary>Rebind page reads to a new page source, unbinding any currently bound row (task hm8k).</summary>
    public void Rebind(PageSource source)
    {
        if (!_source.SameSource(source))
        {
            Unbind();
            _ownedCheckPage = 0;
            _source = source;
            _hold.Rebind(source);
            _mapHold?.Rebind(source);
            _bitmapHold?.Rebind(source);
        }
    }

    public FieldResult Read(RowId? current, ColumnDescriptor column, ReadView? view = null)
    {
        if (Bind(current, view) is { } unbound)
        {
            return unbound;
        }
        NativeValue value = FieldDecoder.Read(_bound!.Value, _table, column, _source, _d, queryTextRoundTrip: _queryTextRoundTrip);
        CostCounters.Current.FieldDecodes++;
        return FieldResult.Of(value);
    }

    public TextFieldRead ReadText(RowId? current, ColumnDescriptor column, ReadView? view = null)
    {
        if (Bind(current, view) is { } unbound)
        {
            return new TextFieldRead(unbound);
        }
        RowView row = _bound!.Value;
        if (_texts is { } texts && texts[column.Ordinal] is var held && held.Generation == _generation)
        {
            CostCounters.Current.TextDecodedUnits += held.Shape.Units;
            return new TextFieldRead(row.Body[held.At], held.Shape);
        }
        CostCounters.Current.FieldDecodes++;
        TextFieldRead read = FieldDecoder.ReadText(row, _table, column, _source, _d, out Range? location, queryTextRoundTrip: _queryTextRoundTrip);
        if (location is { } at)
        {
            (_texts ??= new TextLocation[_table.Columns.Count])[column.Ordinal] = new TextLocation(_generation, at, read.Shape);
        }
        return read;
    }

    public bool IsDeleted(RowId current) => Bind(current, null) is { Failure: CursorFailure.DeletedRecord };

    /// <summary>Binds the current row under <paramref name="view"/> (null: the current images) if needed; null when it is bound, else the failure.</summary>
    private FieldResult? Bind(RowId? current, ReadView? view)
    {
        if (current is not { } root)
        {
            return new FieldResult(default, CursorFailure.NoCurrentRecord);
        }
        // A publication since the row was bound over the current images (W-05/same-width-mutation): the bound row borrows
        // the old image, so it binds again over the current one. One volatile read per field read. A row bound under a
        // registered view stays: the view's images do not change.
        // Through a dynamic source or overlay, an overlay appearing, ending (including Rollback where PublishedSerial does
        // not advance, task hm8k), or changing a private revision of the row's pages rebinds it too.
        ulong serial = _source.Cache.PublishedSerial;
        PrivateOverlay? overlay = view is null ? _source.Overlay : null;
        if (_bound is not null
            && (!ReferenceEquals(view, _boundView)
                || (_boundSharedGeneration != 0 && (_sharedHold is null || _sharedHold.Generation != _boundSharedGeneration))
                || (view is null && (serial != _boundSerial || !ReferenceEquals(overlay, _boundOverlay) || (overlay is not null && !BoundImagesCurrent(overlay))))))
        {
            Unbind();
        }
        if (_bound is null)
        {
            _boundSerial = serial;
            _boundView = view;
            _boundOverlay = overlay;
            _boundRoot = null;
            _boundData = null;
            _boundOwnedMap = null;
            _boundBitmapPage = 0;
            _boundBitmap = null;
            // Live current reads must verify the root page is still owned in OwnedMap (R-CURSOR-1, r-cursor-1b/requery-empty-to-populated
            // call #50: DeleteEveryRow clears OwnedMap/FreeMap while leaving old data-page slots intact, returning 3167 on stale cursors).
            // Registered read views (snapshots) intentionally continue reading their view (call #168).
            if (view is null && !IsPageOwned(root.Page, serial, overlay, out TraversalFailure? ownerFailure))
            {
                return ownerFailure is null
                    ? new FieldResult(default, CursorFailure.DeletedRecord, $"row {root} page {root.Page} is no longer owned")
                    : new FieldResult(default, CursorFailure.Storage, ownerFailure.Predicate);
            }
            // Over the current images the bound row borrows the binding's page hold (or a paired scan navigator's
            // already-held pin when on the same page): consecutive rows on one page share one pin (task 6p9q). Under a
            // view the row owns its pin until the next move.
            TraversalFailure? failure;
            long sharedGen = 0;
            SourceHold? eligibleShared = _sharedHold is { } sh && sh.Source.SameSource(_source) ? sh : null;
            _bound = view is null
                ? RowResolver.Resolve(_hold, eligibleShared, _d, root, out sharedGen, out failure)
                : RowResolver.Resolve(view, _d, root, out failure);
            _boundSharedGeneration = sharedGen;
            if (_bound is null)
            {
                return failure is null
                    ? new FieldResult(default, CursorFailure.DeletedRecord, $"row {root} is deleted")
                    : new FieldResult(default, CursorFailure.Storage, failure.Predicate);
            }
            if (overlay is not null)
            {
                _boundRoot = _source.CurrentImage(overlay, root.Page);
                _boundData = _source.CurrentImage(overlay, _bound.Value.Data.Page);
                if (_table.OwnedMap.Page != 0)
                {
                    _boundOwnedMapLocator = _ownedCheckMapLocator;
                    _boundOwnedMap = _ownedCheckMapImage;
                    _boundBitmapPage = _ownedCheckBitmapPage;
                    _boundBitmap = _ownedCheckBitmapImage;
                }
            }
            CostCounters.Current.RowBinds++;
        }
        return null;
    }

    private bool IsPageOwned(uint page, ulong serial, PrivateOverlay? overlay, out TraversalFailure? failure)
    {
        if (_table.OwnedMap.Page == 0)
        {
            failure = null;
            return true;
        }
        RowLocator effectiveOwned = Transactions.UsageMapRelocator.ResolveEffectiveMapLocator(_table, _table.OwnedMap, _source.Cache, _d, overlay, edits: null);
        if (_ownedCheckPage == page
            && _ownedCheckSerial == serial
            && ReferenceEquals(_ownedCheckOverlay, overlay)
            && _ownedCheckMapLocator == effectiveOwned
            && (overlay is null
                || (_source.CurrentImage(overlay, effectiveOwned.Page) == _ownedCheckMapImage
                    && (_ownedCheckBitmapPage == 0 || _source.CurrentImage(overlay, _ownedCheckBitmapPage) == _ownedCheckBitmapImage))))
        {
            failure = null;
            return _ownedCheckResult;
        }
        bool owned = UsageMaps.ContainsPage(
            _source,
            _mapHold ??= new SourceHold(_source),
            _bitmapHold ??= new SourceHold(_source),
            _d,
            effectiveOwned,
            page,
            out uint bitmapPage,
            out failure);
        if (failure is not null)
        {
            _ownedCheckPage = 0;
            return false;
        }
        _ownedCheckPage = page;
        _ownedCheckSerial = serial;
        _ownedCheckOverlay = overlay;
        _ownedCheckMapLocator = effectiveOwned;
        _ownedCheckMapImage = overlay is not null ? _source.CurrentImage(overlay, effectiveOwned.Page) : null;
        _ownedCheckBitmapPage = bitmapPage;
        _ownedCheckBitmapImage = overlay is not null && bitmapPage != 0 ? _source.CurrentImage(overlay, bitmapPage) : null;
        _ownedCheckResult = owned;
        return owned;
    }

    /// <summary>Whether the bound row's root, data and ownership map pages are still the overlay's current images.</summary>
    private bool BoundImagesCurrent(PrivateOverlay overlay)
    {
        if (_boundRoot is not { } r || _source.CurrentImage(overlay, _bound!.Value.Root.Page) != r
            || _boundData is not { } b || _source.CurrentImage(overlay, _bound.Value.Data.Page) != b)
        {
            return false;
        }
        if (_table.OwnedMap.Page != 0)
        {
            RowLocator effectiveOwned = Transactions.UsageMapRelocator.ResolveEffectiveMapLocator(_table, _table.OwnedMap, _source.Cache, _d, overlay, edits: null);
            if (effectiveOwned != _boundOwnedMapLocator || _source.CurrentImage(overlay, effectiveOwned.Page) != _boundOwnedMap)
            {
                return false;
            }
        }
        return _boundBitmapPage == 0 || _source.CurrentImage(overlay, _boundBitmapPage) == _boundBitmap;
    }

    public void Unbind()
    {
        _bound?.Dispose();
        _bound = null;
        _boundSharedGeneration = 0;
        _boundView = null;
        _boundOverlay = null;
        _boundRoot = null;
        _boundData = null;
        _boundOwnedMap = null;
        _boundBitmapPage = 0;
        _boundBitmap = null;
        _generation++;
    }

    /// <summary>
    /// Whether <paramref name="root"/> reads the same under <paramref name="view"/> as in the current images: the same row
    /// bytes, and the same long values, whose chains lie outside the row (<see cref="SnapshotValues"/>).
    /// </summary>
    public bool SameRow(RowId root, ReadView view)
    {
        if (!IsPageOwned(root.Page, _source.Cache.PublishedSerial, _source.Overlay, out TraversalFailure? ownerFailure) || ownerFailure is not null)
        {
            return false;
        }
        using RowView? then = RowResolver.Resolve(view, _d, root, out TraversalFailure? thenFailure);
        using RowView? now = RowResolver.Resolve(_source, _d, root, out TraversalFailure? nowFailure);
        if (then is not { } a || now is not { } b || thenFailure is not null || nowFailure is not null || !a.Body.SequenceEqual(b.Body))
        {
            return false;
        }
        foreach (ColumnDescriptor column in _table.Columns)
        {
            if (column.UsesLongValueStorage
                && !NativeValue.SameStored(FieldDecoder.Read(a, _table, column, _source, _d), FieldDecoder.Read(b, _table, column, _source, _d)))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Every field of <paramref name="root"/> in the current images, as owned values (a snapshot's copy of a row).</summary>
    public FieldResult[] CopyRow(RowId root)
    {
        var values = new FieldResult[_table.Columns.Count];
        TraversalFailure? failure = null;
        RowView? row = IsPageOwned(root.Page, _source.Cache.PublishedSerial, _source.Overlay, out failure)
            ? RowResolver.Resolve(_source, _d, root, out failure)
            : null;
        using (row)
        {
            foreach (ColumnDescriptor column in _table.Columns)
            {
                values[column.Ordinal] = row is { } bound
                    ? FieldResult.Of(FieldDecoder.Read(bound, _table, column, _source, _d))
                    : failure is null
                        ? new FieldResult(default, CursorFailure.DeletedRecord, $"row {root} is deleted")
                        : new FieldResult(default, CursorFailure.Storage, failure.Predicate);
            }
        }
        CostCounters.Current.FieldDecodes += values.Length;
        return values;
    }

    /// <summary>
    /// Encoded ACE12 temp-table row body length in bytes for <paramref name="root"/> under <paramref name="view"/>
    /// (or the current images when <paramref name="view"/> is null). ACE's snapshot temp table enables Unicode
    /// compression on Text columns (<see cref="TextCompressionPolicy.CompressIfNotLonger"/>), so uncompressed source
    /// Text columns are measured at their compressed length
    /// (r-q24-bookmarks/r2-q1-snap-t-beside-big-snapshot 073f0000 / 00420000,
    /// r-q24-bookmarks/r2-q4-dyn-beside-big-snapshot 073f0000).
    /// </summary>
    public bool TryGetBodyLength(RowId root, ReadView? view, out int bodyLength)
    {
        bodyLength = 0;
        if (view is null)
        {
            if (!IsPageOwned(root.Page, _source.Cache.PublishedSerial, _source.Overlay, out TraversalFailure? ownerFailure) || ownerFailure is not null)
            {
                return false;
            }
            using RowView? resolved = RowResolver.Resolve(_source, _d, root, out TraversalFailure? failure);
            if (resolved is not { } r || failure is not null)
            {
                return false;
            }
            return TryMeasureTempRowBodyLength(r.Body, out bodyLength);
        }
        using RowView? viewResolved = RowResolver.Resolve(view, _d, root, out TraversalFailure? viewFailure);
        if (viewResolved is not { } vr || viewFailure is not null)
        {
            return false;
        }
        return TryMeasureTempRowBodyLength(vr.Body, out bodyLength);
    }

    private bool TryMeasureTempRowBodyLength(ReadOnlySpan<byte> body, out int tempBodyLength)
    {
        tempBodyLength = body.Length;
        bool hasUncompressedText = false;
        foreach (ColumnDescriptor c in _table.Columns)
        {
            if (c.TypeCode == NativeTypes.Text && !c.IsFixed && (c.ExtendedFlags & 0x01) == 0)
            {
                hasUncompressedText = true;
                break;
            }
        }
        if (!hasUncompressedText)
        {
            return true;
        }
        if (!RowEnvelope.TryOpen(body, _d, out RowEnvelope env, out _))
        {
            tempBodyLength = 0;
            return false;
        }
        int knownFixedEnd = _table.KnownFixedEnd(env.ColumnCount, _d);
        int length = body.Length;
        foreach (ColumnDescriptor c in _table.Columns)
        {
            if (c.TypeCode != NativeTypes.Text || c.IsFixed || (c.ExtendedFlags & 0x01) != 0)
            {
                continue;
            }
            FieldRead fr = env.ReadField(c, knownFixedEnd);
            if (fr.Outcome == FieldOutcome.Malformed)
            {
                tempBodyLength = 0;
                return false;
            }
            int spanLen = fr.End - fr.Start;
            if (fr.Outcome == FieldOutcome.Bytes && spanLen > 0)
            {
                ReadOnlySpan<byte> utf16 = body.Slice(fr.Start, spanLen);
                if ((utf16.Length & 1) != 0)
                {
                    tempBodyLength = 0;
                    return false;
                }
                int encodedLen = TextCodec.MeasureEncodedLengthUtf16Le(utf16, TextCompressionPolicy.CompressIfNotLonger);
                length -= utf16.Length - encodedLen;
            }
        }
        tempBodyLength = length;
        return length > 0;
    }

    /// <summary>Unbind and release the held page (cursor Close).</summary>
    public void Dispose()
    {
        Unbind();
        _hold.Dispose();
        _mapHold?.Dispose();
        _bitmapHold?.Dispose();
    }

    /// <summary>Whether <paramref name="root"/> currently resolves to a live row owned by this table.</summary>
    internal bool IsLive(RowId root)
    {
        if (!IsPageOwned(root.Page, _source.Cache.PublishedSerial, _source.Overlay, out TraversalFailure? ownerFailure) || ownerFailure is not null)
        {
            return false;
        }
        using RowView? row = RowResolver.Resolve(_source, _d, root, out TraversalFailure? failure);
        return row is not null && failure is null;
    }

    /// <summary>The live root of this table a bookmark names (CUR-ID: the root locator), or null.</summary>
    public RowId? Validate(ReadOnlySpan<byte> bookmark)
    {
        if (TableBookmark.Decode(bookmark) is not { } root)
        {
            return null;
        }
        if (!IsPageOwned(root.Page, _source.Cache.PublishedSerial, _source.Overlay, out TraversalFailure? ownerFailure) || ownerFailure is not null)
        {
            return null;
        }
        using RowView? row = RowResolver.Resolve(_source, _d, root, out TraversalFailure? failure);
        if (row is null || failure is not null)
        {
            return null;
        }
        using PinLeaseResult pin = _source.PinLease(root.Page);
        return pin.Succeeded && _d.DataPage.Owner.Read(pin.Bytes) == _table.FirstPage ? root : null;
    }
}

/// <summary>An occurrence of a table cursor: the row's root, and its index entry when the cursor follows an index.</summary>
public readonly record struct TableOccurrence(RowId Root, IndexPosition? Entry);

/// <summary>The comparison of a DAO Seek (R-CURSOR-1 CUR-SEEK).</summary>
public enum SeekOperator
{
    Less,
    LessOrEqual,
    Equal,
    GreaterOrEqual,
    Greater,
}

/// <summary>
/// One Seek key component after coercion to its column's stored type. <see cref="InexactAbove"/> marks a value that lies
/// strictly between <see cref="Value"/> and the next stored value (a fractional key for an integer column: r-cursor-1/
/// seek-arguments, `=` 1.5 on a Long column is NoMatch); later components do not matter for such a key.
/// </summary>
public readonly record struct SeekKey(KeyValue Value, bool InexactAbove = false);

/// <summary>Why a Seek or an index change was refused before any movement (the position is unchanged).</summary>
public enum IndexRefusal
{
    None,

    /// <summary>No logical index of that name: DAO 3800.</summary>
    UnknownIndex,

    /// <summary>Seek without a current index: DAO 3019.</summary>
    NoCurrentIndex,

    /// <summary>More key values than index columns: DAO 3250 (checked by the adapter as ACE counts its arguments).</summary>
    TooManyKeys,

    /// <summary>A key column whose type this codec does not encode yet (GUID, Binary, NUMERIC: W-04/private-codecs), or a value that does not fit it.</summary>
    KeyNotEncodable,

    /// <summary>
    /// An indexed Text seek on a column whose sort order is outside the General family: NotModelled.SortOrder, counted as
    /// TextSeek (II-05 §4, T-IDX-06, T-CAT-05). A full scan still reads the table.
    /// </summary>
    SortOrderNotModelled,

    /// <summary>A storage or format failure in the index or the row traversal.</summary>
    Storage,
}

/// <summary>
/// The native table cursor (W-04/table-cursor, W-04/key-navigation; II-07 §§2–4): the cursor algorithms over the actual
/// cache and value services. Without an index it walks storage order (CUR-EMPTY-PAGES); with an index it walks the
/// physical tree's entry order (II-05 §7.2). It applies the qualified movement rules (CUR-POS), reports the exact
/// TableDef row count at open (CUR-POP), and gives the root locator as its bookmark in either order (CUR-ID). Changing
/// the index moves to the first row of the new order (r-cursor-1/id-index-switch). Seek follows CUR-SEEK.
/// </summary>
public sealed class TableCursor : IRecordCursor, IRowPositioned, IMutableCursor
{
    private readonly PageSource _cache;
    private readonly FormatDescriptor _d;
    private readonly ulong _pageCount;
    private readonly ScanSource _scan;
    private readonly RowBinding _row;
    private IOrderedSource<TableOccurrence> _order;
    private PositionState<TableOccurrence>? _position;
    private IndexNavigator? _index;
    private ColumnDescriptor?[] _keyColumns = []; // the current index's key columns, resolved once per SetIndex (task v4n6)
    private FieldKeyCodec?[] _keyCodecs = []; // their codecs, chosen once per index (II-05 §6.1); null with the refusal below
    private KeyCodecRefusal[] _keyRefusals = [];
    private byte[] _keyScratch = []; // the Seek key, sized for the index's widest fields: no allocation per Seek
    private long _rowCount;
    private ulong _rowCountSerial;
    private PrivateOverlay? _rowCountOverlay;
    private TransactionCoordinator? _registeredCoordinator;

    private TableCursor(PageSource cache, FormatDescriptor d, TableDefinition table, ulong pageCount, ScanSource source, ulong fileIncarnation, ulong tableIncarnation)
    {
        _cache = cache;
        _d = d;
        _pageCount = pageCount;
        Table = table;
        _scan = source;
        FileIncarnation = fileIncarnation;
        TableIncarnation = tableIncarnation;
        _row = new RowBinding(cache, d, table, source.Navigator.Hold);
        _order = new StorageOrder(source);
        // A-04 §6.3 (P2, T-LARGE-14): for Type 0x01 indirect bitmap maps, defer initial storage-order positioning
        // until a storage-order property/move is actually accessed so Open + SetIndex + Seek reads 0 data-map bitmaps.
        if (!source.Navigator.IsReferenceMap)
        {
            _position = new PositionState<TableOccurrence>(_order, forwardOnly: false);
        }
        _rowCount = table.RowCount;
        _rowCountSerial = cache.Cache.PublishedSerial;
        _rowCountOverlay = cache.Overlay;
        if (cache.Coordinator is { } coordinator)
        {
            coordinator.Register(this);
            _registeredCoordinator = coordinator;
        }
    }

    public TableDefinition Table { get; }

    public ulong FileIncarnation { get; }

    public ulong TableIncarnation { get; }

    /// <summary>The current logical index, or null in storage order.</summary>
    public LogicalIndex? Index { get; private set; }

    /// <param name="cache">The pages the cursor reads: the committed images, or a Workspace's overlay, whose own unpublished
    /// rows it then reads (tasks rf2n, hm8k).</param>
    public static TableCursor? Open(PageSource cache, FormatDescriptor d, TableDefinition table, ulong pageCount, ulong tableIncarnation, out TraversalFailure? failure)
    {
        ScanNavigator? navigator = ScanNavigator.Open(cache, d, table, pageCount, out failure);
        return navigator is null ? null : new TableCursor(cache, d, table, pageCount, new ScanSource(navigator), cache.Cache.FileIncarnation, tableIncarnation);
    }

    /// <summary>
    /// Open an independent table-type cursor over the same table in storage order, at row 1 (or Empty), with no index
    /// (r-cursor-1b/clone-by-type-and-properties, r-cursor-1b/clone-chain-close-orders).
    /// </summary>
    public TableCursor? Clone(out TraversalFailure? failure, PageSource? source = null, ulong? pageCount = null)
    {
        PageSource pages = source ?? _cache;
        ulong extent = PageAllocator.ExtentOf(pages.Cache, pageCount ?? _pageCount, pages.Overlay);
        ScanNavigator? navigator = ScanNavigator.Open(pages, _d, Table, extent, out failure);
        return navigator is null ? null : new TableCursor(pages, _d, Table, extent, new ScanSource(navigator), FileIncarnation, TableIncarnation);
    }

    private PositionState<TableOccurrence> Position =>
        _position ??= new PositionState<TableOccurrence>(_order, forwardOnly: false);

    public bool Bof => Position.Bof;

    public bool Eof => Position.Eof;

    public bool NoMatch => Position.NoMatch;

    /// <summary>Current position tag for DAO-level named refusals.</summary>
    public PositionTag PositionTag => Position.Tag;

    /// <summary>The table-type RecordCount: live TableDef RowCount, refreshed when the cache publishes or overlay changes (CUR-POP, task hm8k).</summary>
    public long RecordCount
    {
        get
        {
            ulong serial = _cache.Cache.PublishedSerial;
            PrivateOverlay? overlay = _cache.Overlay;
            if (serial != _rowCountSerial || overlay is not null || !ReferenceEquals(overlay, _rowCountOverlay))
            {
                using PinLeaseResult pin = overlay is not null ? overlay.PinLease(Table.FirstPage) : _cache.Cache.PinLease(Table.FirstPage);
                if (pin.Succeeded && pin.Bytes.Length == _d.PageSize && pin.Bytes[_d.DataPage.Kind.Offset] == 0x02)
                {
                    _rowCount = (long)_d.TableDef.RowCount.Read(pin.Bytes);
                }
                _rowCountSerial = serial;
                _rowCountOverlay = overlay;
            }
            return _rowCount;
        }
    }

    private RowId? CurrentRoot => Position.Current?.Root;

    public RowId? CurrentRow => CurrentRoot;

    public RowToken? Current => CurrentRoot is { } root ? new RowToken(FileIncarnation, TableIncarnation, root) : null;

    public MoveOutcome MoveFirst() => Moved(Position.MoveFirst());

    public MoveOutcome MoveLast() => Moved(Position.MoveLast());

    public MoveOutcome MoveNext() => Moved(Position.MoveNext());

    public MoveOutcome MovePrevious() => Moved(Position.MovePrevious());

    public MoveOutcome Move(long rows) => Moved(Position.Move(rows));

    /// <summary>The traversal failure behind the last movement, when the scan or index walk stopped on a storage problem.</summary>
    public TraversalFailure? LastTraversalFailure => _index?.LastFailure ?? _scan.LastFailure;

    private MoveOutcome Moved(MoveOutcome outcome)
    {
        _row.Unbind();
        return outcome;
    }

    /// <summary>
    /// Follow the named logical index (null or empty: storage order). The cursor moves to the first row of the new order,
    /// whatever row was current (r-cursor-1/id-index-switch: from (1,20) on PK_C, IX_AA gives (1,10) and PK_C again (1,30));
    /// an unknown name changes nothing.
    /// </summary>
    public IndexRefusal SetIndex(string? name)
    {
        IndexNavigator? navigator = null;
        LogicalIndex? logical = null;
        ColumnDescriptor?[] keyColumns = [];
        FieldKeyCodec?[] codecs = [];
        KeyCodecRefusal[] refusals = [];
        int keyBytes = 0;
        if (!string.IsNullOrEmpty(name))
        {
            logical = Table.FindIndex(name);
            if (logical is null || Table.PhysicalOf(logical) is not { } physical)
            {
                return IndexRefusal.UnknownIndex;
            }
            navigator = new IndexNavigator(_cache, _d, physical, Table.FirstPage);
            keyColumns = [.. physical.Columns.Select(ic => Table.Columns.FirstOrDefault(c => c.PhysicalNumber == ic.PhysicalNumber))];
            codecs = new FieldKeyCodec?[keyColumns.Length];
            refusals = new KeyCodecRefusal[keyColumns.Length];
            for (int i = 0; i < keyColumns.Length; i++)
            {
                KeyCodecRefusal refusal = KeyCodecRefusal.TypeNotEncoded;
                codecs[i] = keyColumns[i] is { } column ? IndexKeys.CodecFor(column, out refusal, physical.Columns[i].Ascending) : null;
                refusals[i] = refusal;
                if (codecs[i] is { } codec)
                {
                    keyBytes += codec.MaxFieldBytes;
                }
                else if (refusal == KeyCodecRefusal.SortOrderNotModelled
                    && keyColumns[i]?.TextSort is { } textSort
                    && !LocaleTextKeys.IsCatalogOnlyUnsupportedSentinel(textSort)
                    && LocaleTextKeys.IsSupported(textSort))
                {
                    keyBytes += LocaleTextKeys.MaxFieldBytesFor(255);
                }
            }
        }
        IOrderedSource<TableOccurrence> order = navigator is null ? new StorageOrder(_scan) : new IndexOrder(navigator);
        var position = new PositionState<TableOccurrence>(order, forwardOnly: false);
        if (navigator?.LastFailure is not null)
        {
            return IndexRefusal.Storage;
        }
        _row.Unbind();
        if (navigator is not null)
        {
            _scan.Navigator.Hold.Release();
        }
        _index = navigator;
        _keyColumns = keyColumns;
        _keyCodecs = codecs;
        _keyRefusals = refusals;
        if (_keyScratch.Length < keyBytes)
        {
            _keyScratch = new byte[keyBytes];
        }
        _order = order;
        _position = position;
        Index = logical;
        return IndexRefusal.None;
    }

    private TableOccurrence? Locate(IndexNavigator? navigator, RowId root)
    {
        if (navigator is null)
        {
            return new TableOccurrence(root, null);
        }
        // Key-directed O(log N) index lookup (Wave 5: ISAM-01/ISAM-12/FMT-03) when the current row's index key can be
        // encoded with the active index's codecs; falls back to linear Find(root) for unencodable or exotic entries.
        if (ReferenceEquals(navigator, _index) && TryEncodeStoredKey(root, navigator.Index, out int keyLen, out bool allNull))
        {
            if (allNull && navigator.Index.IgnoreNulls(_d.IndexDescriptor))
            {
                return null;
            }
            if (navigator.FindEntry(_keyScratch.AsSpan(0, keyLen), root) is { } hit)
            {
                return CaptureOccurrence(hit);
            }
            if (navigator.LastFailure is not null)
            {
                return null;
            }
        }
        return navigator.Find(root) is { } entry ? CaptureOccurrence(entry) : null;
    }

    private bool TryEncodeStoredKey(RowId root, PhysicalIndex physical, out int keyLength, out bool allNull)
    {
        keyLength = 0;
        allNull = true;
        int colCount = physical.Columns.Count;
        if (colCount == 0 || _keyColumns.Length != colCount || _keyCodecs.Length != colCount)
        {
            return false;
        }
        // Resolve the candidate root directly without mutating _row's current-record binding (so bookmark relocation
        // never reads a previously bound row or leaves an omitted candidate bound on failure).
        using RowView? resolved = RowResolver.Resolve(_cache, _d, root, out TraversalFailure? resolveFailure);
        if (resolved is not { } rv || resolveFailure is not null)
        {
            return false;
        }
        int capacity = Math.Max(IndexKeys.MaxUnshortenedKey + 2, _keyScratch.Length);
        if (_keyScratch.Length < capacity)
        {
            _keyScratch = new byte[capacity];
        }
        int length = 0;
        for (int i = 0; i < colCount; i++)
        {
            ColumnDescriptor? col = _keyColumns[i];
            if (col is null || _keyCodecs[i] is not { } fc || col.CalculatedResultType is not null)
            {
                return false;
            }
            FieldResult fr = FieldResult.Of(FieldDecoder.Read(rv, Table, col, _cache, _d, queryTextRoundTrip: false));
            if (!fr.Succeeded)
            {
                return false;
            }
            if (fr.Value.Kind != NativeKind.Null)
            {
                allNull = false;
            }
            if (EntryKeys.ValueOf(fr.Value) is not { } keyVal
                || (colCount > 1 && keyVal.Kind == KeyValueKind.Bytes && keyVal.Bytes.Length == 0))
            {
                return false;
            }
            int needed = length + fc.MaxFieldBytes;
            if (needed > _keyScratch.Length)
            {
                Array.Resize(ref _keyScratch, Math.Max(needed, _keyScratch.Length * 2));
            }
            if (!IndexKeys.TryWriteField(_keyScratch.AsSpan(length), fc, physical.Columns[i].Ascending, keyVal, out int written, TextKeyExtent.IndexedPrefix))
            {
                return false;
            }
            length += written;
        }
        keyLength = IndexKeys.FinishComposite(_keyScratch, length);
        return true;
    }

    private TableOccurrence CaptureOccurrence(IndexPosition hit) =>
        _order is IndexOrder indexOrder ? indexOrder.Capture(hit) : new TableOccurrence(hit.Row, hit);

    /// <summary>The column of the current index's key field <paramref name="i"/>, or null when the table has none.</summary>
    public ColumnDescriptor? KeyColumn(int i) => _keyColumns[i];

    /// <summary>
    /// Seek in the current index (R-CURSOR-1 CUR-SEEK, II-05 §7.3): the keys are the first index columns' values, Text
    /// arguments whole. With a full key, `=`, `>=` and `<=` take the first duplicate, `>` the row after the group and `<`
    /// the row before it; with a short key the bounds are field prefixes, `>` lands like `>=` and `<=` like `<`. A key
    /// past 510 bytes, full or short, takes the stored long-key finish first. A miss sets NoMatch and the seek-miss state
    /// of its direction. A refusal changes nothing.
    /// </summary>
    public IndexRefusal Seek(SeekOperator op, ReadOnlySpan<SeekKey> keys, out bool found)
    {
        found = false;
        if (_index is not { } index)
        {
            return IndexRefusal.NoCurrentIndex;
        }
        int columns = index.Index.Columns.Count;
        if (keys.Length > columns)
        {
            return IndexRefusal.TooManyKeys;
        }
        // The key is built in the cursor's scratch, sized by SetIndex for the index's codecs and grown once for a Text
        // argument longer than 255 units (task v4n6: no allocation per Seek in the steady state). Only the fields the
        // Seek gives are encoded: a later Text column of another order does not refuse a Seek on the fields before it,
        // whose order needs no Text comparison.
        int needed = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            if (_keyCodecs[i] is { } codec)
            {
                needed += keys[i].Value.Kind switch
                {
                    KeyValueKind.Text => codec.MaxFieldBytesFor(keys[i].Value.Text.Length),
                    KeyValueKind.Bytes => IndexKeys.ChunkedFieldBytes(Math.Max(keys[i].Value.Bytes.Length, 1)),
                    _ => codec.MaxFieldBytes,
                };
            }
            else if (_keyRefusals[i] == KeyCodecRefusal.SortOrderNotModelled
                && _keyColumns[i]?.TextSort is { } textSort
                && !LocaleTextKeys.IsCatalogOnlyUnsupportedSentinel(textSort)
                && LocaleTextKeys.IsSupported(textSort))
            {
                needed += keys[i].Value.Kind == KeyValueKind.Text
                    ? LocaleTextKeys.MaxFieldBytesFor(keys[i].Value.Text.Length)
                    : 1;
            }
            else if (_keyRefusals[i] == KeyCodecRefusal.SortOrderNotModelled)
            {
                CostCounters.Current.SortOrderTextSeekRefusals++;
                return IndexRefusal.SortOrderNotModelled;
            }
            else
            {
                return IndexRefusal.KeyNotEncodable;
            }
        }
        if (_keyScratch.Length < needed)
        {
            _keyScratch = new byte[needed];
        }
        Span<byte> buffer = _keyScratch;
        int length = 0;
        bool inexact = false;
        bool inexactAscending = true;
        for (int i = 0; i < keys.Length; i++)
        {
            // CUR-SEEK: a Text argument is encoded whole, not cut to the 255 units an entry keeps (TextKeyExtent).
            int written;
            if (_keyCodecs[i] is { } codec)
            {
                if (!IndexKeys.TryWriteField(buffer[length..], codec, index.Index.Columns[i].Ascending, keys[i].Value, out written, TextKeyExtent.WholeSeekArgument))
                {
                    return IndexRefusal.KeyNotEncodable;
                }
            }
            else
            {
                TextSortOrder textSort = _keyColumns[i]!.TextSort!.Value;
                if (keys[i].Value.Kind is not (KeyValueKind.Null or KeyValueKind.Text))
                {
                    return IndexRefusal.KeyNotEncodable;
                }
                if (!LocaleTextKeys.TryEncodeField(textSort, keys[i].Value, index.Index.Columns[i].Ascending, buffer[length..], out written, TextKeyExtent.WholeSeekArgument))
                {
                    CostCounters.Current.SortOrderTextSeekRefusals++;
                    return IndexRefusal.SortOrderNotModelled;
                }
            }
            length += written;
            if (keys[i].InexactAbove)
            {
                inexact = true;
                inexactAscending = index.Index.Columns[i].Ascending;
                break;
            }
        }
        bool full = !inexact && keys.Length == columns;
        // A key past 510 bytes is stored shortened (II-05 §6), and ACE finishes a Seek key the same way, a partial one
        // too, then compares bytes (CUR-SEEK, r-cursor-1-seek-keys/long-partial-keys-accdb, -mdb): a shortened partial
        // key is a prefix of no entry, so `=` is NoMatch, and the other operators land at its digest's place among the
        // entries that share its first 508 bytes (`>=` é×255 on (K, N) lands beyond both é×255 rows).
        length = IndexKeys.FinishComposite(buffer, length);
        ReadOnlySpan<byte> q = buffer[..length];
        IndexPosition? landing;
        if (inexact)
        {
            IndexPosition? boundary = inexactAscending
                ? index.LowerBound(KeyBound.After(q))
                : index.LowerBound(KeyBound.Low(q));
            if (index.LastFailure is not null)
            {
                return IndexRefusal.Storage;
            }
            landing = op switch
            {
                SeekOperator.Equal => null,
                SeekOperator.GreaterOrEqual or SeekOperator.Greater => boundary,
                _ => index.Before(boundary),
            };
        }
        else if (full && op == SeekOperator.Greater)
        {
            // Single B-tree descent directly to the strict upper bound KeyBound.After(q), avoiding a wasted Low(q) descent.
            landing = index.LowerBound(KeyBound.After(q));
        }
        else
        {
            IndexPosition? lowerBound = index.LowerBound(KeyBound.Low(q));
            if (index.LastFailure is not null)
            {
                return IndexRefusal.Storage;
            }
            landing = op switch
            {
                SeekOperator.Equal => lowerBound is { } eqLb && index.KeyMatches(eqLb, KeyBound.Low(q)) ? lowerBound : null,
                SeekOperator.GreaterOrEqual or SeekOperator.Greater => lowerBound,
                SeekOperator.LessOrEqual => full && lowerBound is { } leLb && index.KeyMatches(leLb, KeyBound.Low(q)) ? lowerBound : index.Before(lowerBound),
                _ => index.Before(lowerBound),
            };
        }
        if (index.LastFailure is not null)
        {
            return IndexRefusal.Storage;
        }
        _row.Unbind();
        if (landing is { } hit)
        {
            Position.SeekFound(CaptureOccurrence(hit));
            found = true;
        }
        else
        {
            Position.SeekMissed(afterDirection: op is SeekOperator.Equal or SeekOperator.GreaterOrEqual or SeekOperator.Greater);
        }
        return IndexRefusal.None;
    }

    /// <summary>The current row's bookmark (its root locator), or the failure when there is no current row.</summary>
    public byte[]? GetBookmark(out CursorFailure? failure)
    {
        failure = null;
        if (CurrentRoot is not { } root)
        {
            failure = CursorFailure.NoCurrentRecord;
            return null;
        }
        return TableBookmark.Encode(root);
    }

    /// <summary>
    /// PercentPosition (R-CURSOR-1 CUR-POP, qualified in qualified.md; T-ISAM-12): 0 at BOF; at EOF 100 in storage order,
    /// also on an empty table, and 0 under an index. In storage order the scale is the usage map's data pages, empty ones included: 100 * (page ordinal +
    /// rank among the page's live rows / its live rows) / pages (r-cursor-1-pct/getter-walk-u, -h, -g; percent-table-pages).
    /// Under a single-leaf index it maps 0-based ordinal through 24-bit fixed point <c>((ord * 0xFFFFFF / N) * N / 0xFFFFFF)</c>
    /// before dividing by RecordCount, matching <c>r-cursor-1-pct/index-u</c> (256), <c>index-g</c> (175, period-5),
    /// <c>r-q65</c> (<c>S3..S10</c>), and <c>evidence/r-q89-ready-gate/percent-position-multipage-ladder-accdb</c> (<c>T20</c>, period-4).
    /// </summary>
    public float? PercentPosition(out CursorFailure? failure)
    {
        failure = null;
        PositionState<TableOccurrence> pos = Position;
        if (pos.Eof)
        {
            // Under an index EOF reads 0 (r-def-cursor-dao/mdb-pos-table, PK_T); in storage order 100 (percent-table-pages).
            return _index is null ? 100f : 0f;
        }
        if (pos.Bof)
        {
            // r-def-cursor-dao/mdb-pos-table #49: MoveFirst -> MovePrevious -> BOF returns 0f.
            // r-q68-ready-gate/mdb-pos-create-pages-and-date-append-accdb #40: MoveLast -> Delete -> PercentPosition
            // -> MovePrevious -> BOF (retreated deleted last-row anchor) still fails 3021 (NoCurrentRecord).
            if (_index is not null && pos.BofFromDeletedRetreat)
            {
                failure = CursorFailure.NoCurrentRecord;
                return null;
            }
            return 0f;
        }
        if (pos.Tag == PositionTag.Deleted && pos.DeletedAnchor is { } deleted && _index is { } deletedIndex)
        {
            // r-def-cursor-dao/mdb-pos-table (#117, #126, #129, #136) and
            // r-q63-ready-gate/percent-position-table-and-index-accdb-mdb (#67-#70, #253-#254):
            // under an index, PercentPosition on a deleted row resolves to the successor index entry's ordinal
            // (0 on the deleted first row; (nextOrdinal - 1) / RecordCount on an intermediate deleted row), failing
            // 3021 ("No current record.") when deleting the last row (hasPrev && !hasNext); peeking the successor
            // also shifts the underlying B-tree cursor forward to that successor before the next MoveNext.
            TableOccurrence next;
            if (pos.DeletedAnchorAtSuccessor)
            {
                next = deleted;
            }
            else
            {
                bool hasPrev = _order is IndexOrder idxOrder
                    ? idxOrder.HasPreviousBeforeDeleted(deleted)
                    : _order.PreviousBeforeDeleted(deleted) is not null;
                TableOccurrence? nextOcc = _order.NextAfterDeleted(deleted);
                if (nextOcc is not { } n)
                {
                    if (hasPrev)
                    {
                        pos.RetreatDeletedAnchorToBof();
                        failure = CursorFailure.NoCurrentRecord;
                        return null;
                    }
                    failure = CursorFailure.NotObserved;
                    return null;
                }
                pos.AdvanceDeletedAnchor(n);
                if (!hasPrev)
                {
                    return 0f;
                }
                next = n;
            }
            if (!deletedIndex.TryGetLeafPosition(next.Root, next.Entry, out int dLeafOrd, out int dEntryOrd, out int dLeafCount, out int dLeaves))
            {
                failure = deletedIndex.LastFailure is not null ? CursorFailure.Storage : CursorFailure.NotObserved;
                return null;
            }
            if (dLeaves > 1)
            {
                return MultiLeafPercentPosition(dLeafOrd, dEntryOrd, dLeafCount, dLeaves);
            }
            return SingleLeafPercentPosition(dEntryOrd, dLeafCount, RecordCount);
        }
        if (pos.Current is not { } current)
        {
            failure = CursorFailure.NotObserved; // the seek-miss state: neither BOF nor EOF, no current row
            return null;
        }
        if (_index is { } index)
        {
            if (!index.TryGetLeafPosition(current.Root, current.Entry, out int leafOrdinal, out int entryOrdinal, out int leafEntryCount, out int leafCount))
            {
                failure = index.LastFailure is not null ? CursorFailure.Storage : CursorFailure.NotObserved;
                return null;
            }
            if (leafCount > 1)
            {
                return MultiLeafPercentPosition(leafOrdinal, entryOrdinal, leafEntryCount, leafCount);
            }
            return SingleLeafPercentPosition(entryOrdinal, leafEntryCount, RecordCount);
        }
        ScanNavigator scan = _scan.Navigator;
        if (scan.PagePosition(current.Root, out _) is not (int page, int rank, int live))
        {
            failure = CursorFailure.Storage;
            return null;
        }
        return (float)(100.0 * ((double)page * live + rank) / ((double)scan.PageCount * live));
    }

    // R-CURSOR-1 CUR-POP (evidence/r-q90-ready-gate/percent-position-multileaf-index-accdb a9f9988558.a1 p1 TMulti.IX_K,
    // evidence/r-q55-cat-pct/pct-sparse-and-indexed DL.IX_K): on a multi-leaf index, ACE 16 computes the 24-bit fixed-point
    // B-tree position pos24 = (leafOrdinal * 0xFFFFFF) / N_leaves + (entryOrdinal * (0xFFFFFF / N_leaves)) / leafEntryCount,
    // then quantizes to totalScale = N_leaves * leafEntryCount via rank = (pos24 * totalScale) / 0xFFFFFF.
    private static float MultiLeafPercentPosition(int leafOrdinal, int entryOrdinal, int leafEntryCount, int leafCount)
    {
        if (leafCount <= 0 || leafEntryCount <= 0)
        {
            return 0f;
        }
        long leafSpan = 0xFFFFFFL / leafCount;
        long pLeaf = ((long)leafOrdinal * 0xFFFFFFL) / leafCount;
        long pEntry = ((long)entryOrdinal * leafSpan) / leafEntryCount;
        long pos24 = pLeaf + pEntry;
        long totalScale = (long)leafCount * leafEntryCount;
        long rank = (pos24 * totalScale) / 0xFFFFFFL;
        return (float)(100.0 * rank / totalScale);
    }

    // R-CURSOR-1 CUR-POP (evidence/r-q65-ready-gate/percent-position-small-and-outer-rollback-accdb 6f38ad30ea.a1 S3-S10,
    // r-q63-ready-gate/percent-position-table-and-index-accdb-mdb rst_s): on a single-leaf index, ACE 16 maps 0-based
    // entryOrdinal through 24-bit fixed point (entryOrdinal * 0xFFFFFF / N_leaf) * N_leaf / 0xFFFFFF before dividing by RecordCount.
    private static float SingleLeafPercentPosition(int entryOrdinal, int leafEntryCount, long recordCount)
    {
        if (leafEntryCount <= 0 || recordCount <= 0 || entryOrdinal <= 0)
        {
            return 0f;
        }
        int rank = (int)((((long)entryOrdinal * 0xFFFFFFL) / leafEntryCount) * leafEntryCount / 0xFFFFFFL);
        return (float)(100.0 * rank / recordCount);
    }

    /// <summary>
    /// PercentPosition assignment. Under an index (qualified: r-cursor-1-pct/index-u, index-g): the row at ordinal
    /// trunc(percent * RecordCount / 100), RecordCount itself giving the last row; outside that, 3001 as on a dynaset (the
    /// index bounds are not observed separately). An empty table refuses with 3001 (r-cursor-1b/position-assign-empty-single).
    /// In storage order (<see cref="StoragePercentLanding"/>), ACE quantizes through <c>m = trunc(percent * RecordCount / 100)</c>
    /// and 24-bit fixed point <c>p24 = (m &lt;&lt; 24) / RecordCount</c>, landing on usage-map page <c>max(((p24 * N) &gt;&gt; 24) - 1, 0)</c>
    /// (skipping empty pages forward) at live-row rank <c>min((((p24 * (k + 1)) &amp; 0xFFFFFF) * (2 * live + 1)) &gt;&gt; 25, live - 1)</c>
    /// (r-cursor-1-pct/assign-fresh-u, assign-fresh-h, assign-fresh-g, r-cursor-1-pct2, r-cursor-1-pct3, r-cursor-1-pct4,
    /// r-cursor-1b/percent-table-pages, r-q63-ready-gate/percent-position-table-and-index-accdb-mdb, r-q72-q3, and
    /// evidence/r-q89-ready-gate/percent-position-multipage-ladder-accdb).
    /// </summary>
    public CursorFailure? SetPercentPosition(float percent)
    {
        if (Position.Tag == PositionTag.Empty)
        {
            return CursorFailure.OutOfRange;
        }
        if (!float.IsFinite(percent))
        {
            return CursorFailure.OutOfRange;
        }
        long recordCount = RecordCount;
        if (recordCount <= 0)
        {
            return CursorFailure.OutOfRange;
        }
        TableOccurrence? landing;
        if (_index is { } index)
        {
            if (!index.TryGetLeafCount(out int leafCount))
            {
                return CursorFailure.Storage;
            }
            if (leafCount > 1)
            {
                double target = Math.Truncate(percent * (double)recordCount / 100.0);
                if (percent < 0f || percent > 100f || target < 0 || target > recordCount)
                {
                    return CursorFailure.OutOfRange;
                }
                // R-CURSOR-1 CUR-POP (evidence/r-q90-ready-gate/percent-position-multileaf-index-accdb a9f9988558.a1,
                // evidence/r-q55-cat-pct/pct-sparse-and-indexed DL.IX_K):
                // ACE 16 quantizes m = trunc(percent * RecordCount / 100) into 24-bit fixed point
                // p24 = (m << 24) / RecordCount, selects leaf k = (p24 * N_leaves) >> 24, and lands on entry
                // min((rem24 * (2 * leafEntries + 1)) >> 25, leafEntries - 1) where rem24 = (p24 * N_leaves) & 0xFFFFFF.
                long m = (long)target;
                IndexPosition? leafHit;
                if (m >= recordCount)
                {
                    leafHit = index.Last();
                }
                else
                {
                    long p24 = (m << 24) / recordCount;
                    long scaled = p24 * leafCount;
                    int leafOrd = (int)(scaled >> 24);
                    long rem24 = scaled & 0xFFFFFFL;
                    leafHit = index.AtLeafPosition24(leafOrd, rem24);
                }
                if (leafHit is null && index.LastFailure is null)
                {
                    return CursorFailure.OutOfRange;
                }
                landing = leafHit is { } lh ? CaptureOccurrence(lh) : null;
            }
            else
            {
                long count = recordCount;
                double target = Math.Truncate(percent * (double)count / 100.0);
                if (target < 0 || target > count)
                {
                    return CursorFailure.OutOfRange;
                }
                long steps = Math.Min((long)target, count - 1);
                IndexPosition? p = index.First();
                if (p is null && index.LastFailure is null)
                {
                    return CursorFailure.OutOfRange;
                }
                for (long i = 0; i < steps && p is { } at; i++)
                {
                    p = index.Next(at);
                }
                if (p is null && index.LastFailure is null)
                {
                    return CursorFailure.OutOfRange;
                }
                landing = p is { } hit ? CaptureOccurrence(hit) : null;
            }
        }
        else
        {
            RowId? root = StoragePercentLanding.Approximate(_scan.Navigator, percent, out CursorFailure? refusal, recordCount);
            if (refusal is not null)
            {
                return refusal;
            }
            landing = root is { } r ? new TableOccurrence(r, null) : _order.Previous(null);
        }
        if (landing is not { } occurrence)
        {
            return CursorFailure.Storage;
        }
        _row.Unbind();
        return Position.Seek(occurrence) ? null : CursorFailure.Storage;
    }

    /// <summary>Position on the row a bookmark names, when it is a live row of this table, in the current order.</summary>
    public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark)
    {
        if (_row.Validate(bookmark) is not { } root || Locate(_index, root) is not { } occurrence)
        {
            return CursorFailure.InvalidBookmark;
        }
        _row.Unbind();
        return Position.Seek(occurrence) ? null : CursorFailure.InvalidBookmark;
    }

    public FieldResult Read(string fieldName)
    {
        ColumnDescriptor? column = Table.FindColumn(fieldName);
        return column is null ? new FieldResult(default, CursorFailure.UnknownField, fieldName) : Read(column);
    }

    public FieldResult Read(ColumnDescriptor column) =>
        Position.Tag == PositionTag.Deleted
            ? new FieldResult(default, CursorFailure.DeletedRecord, "the current record was deleted")
            : _row.Read(CurrentRoot, column);

    public TextFieldRead ReadText(ColumnDescriptor column) =>
        Position.Tag == PositionTag.Deleted
            ? new TextFieldRead(new FieldResult(default, CursorFailure.DeletedRecord, "the current record was deleted"))
            : _row.ReadText(CurrentRoot, column);

    public void OnRowDeleted()
    {
        _row.Unbind();
        Position.MarkDeleted();
    }

    public int? OnRowInserted(RowId row) => null;

    public void OnRowUpdated()
    {
        if (_position?.Current is { } at && _index is { } index && _order is IndexOrder)
        {
            // O(1) fast path (Wave 5: ISAM-01/FMT-03): when the row still sits at its current leaf/ordinal
            // (e.g. non-indexed payload update), revalidate in place without scanning or descending the tree.
            TableOccurrence? relocated;
            if (at.Entry is { } curPos && index.TryRevalidateInPlace(curPos) is { } same)
            {
                relocated = CaptureOccurrence(same);
            }
            else if (index.LastFailure is not null)
            {
                relocated = null;
            }
            else
            {
                relocated = Locate(index, at.Root);
            }
            if (relocated is { } hit)
            {
                _position.Seek(hit);
                if (_cache.Coordinator is { Depth: > 0 } coordinator && !ReferenceEquals(_registeredCoordinator, coordinator))
                {
                    _registeredCoordinator?.Unregister(this);
                    coordinator.Register(this);
                    _registeredCoordinator = coordinator;
                }
            }
        }
    }

    internal void OnTransactionRollback()
    {
        _row.Unbind();
        if (_position?.Current is not { } at)
        {
            return;
        }
        if (_index is { } index && _order is IndexOrder indexOrder)
        {
            if (Locate(index, at.Root) is { } reverted)
            {
                _position.Seek(reverted);
            }
            else
            {
                indexOrder.ClearCurrentKey();
                _position.MarkRolledBackNoCurrent();
            }
            return;
        }
        if (!_row.IsLive(at.Root))
        {
            _position.MarkRolledBackNoCurrent();
        }
    }

    public void Dispose()
    {
        _registeredCoordinator?.Unregister(this);
        _registeredCoordinator = null;
        _row.Dispose();
        _scan.Dispose();
    }

    /// <summary>Storage order as table occurrences.</summary>
    private sealed class StorageOrder(ScanSource scan) : IOrderedSource<TableOccurrence>
    {
        public TableOccurrence? Next(TableOccurrence? after) => scan.Next(after?.Root) is { } r ? new TableOccurrence(r, null) : null;

        public TableOccurrence? Previous(TableOccurrence? before) => scan.Previous(before?.Root) is { } r ? new TableOccurrence(r, null) : null;
    }

    /// <summary>
    /// Index entry order as table occurrences. A move starts from the current entry revalidated when its row still sits at
    /// the same key (W-05/same-width-mutation); when another cursor deleted the row (r-def-cursor-dao/delete-by-other-cursor-current-row)
    /// or changed its key (r-cursor-1/id-key-change), movement continues from the entry's prior key place.
    /// </summary>
    private sealed class IndexOrder(IndexNavigator index) : IOrderedSource<TableOccurrence>
    {
        private byte[] _currentKey = [];
        private int _currentKeyLen;
        private bool _hasCurrentKey;

        public TableOccurrence Capture(IndexPosition position)
        {
            _hasCurrentKey = index.TryCopyKeyBytes(position, ref _currentKey, out _currentKeyLen);
            return new TableOccurrence(position.Row, position);
        }

        public void ClearCurrentKey()
        {
            _hasCurrentKey = false;
            _currentKeyLen = 0;
        }

        private TableOccurrence? Finish(IndexPosition? position)
        {
            if (position is { } p)
            {
                return Capture(p);
            }
            _hasCurrentKey = false;
            return null;
        }

        public TableOccurrence? Next(TableOccurrence? after)
        {
            IndexPosition? p;
            if (after?.Entry is { } e)
            {
                IndexPosition? cur = index.Revalidate(e);
                if (cur is { } r && (!_hasCurrentKey || index.KeyEquals(r, _currentKey.AsSpan(0, _currentKeyLen))))
                {
                    p = index.Next(r);
                }
                else
                {
                    p = _hasCurrentKey
                        ? index.NextAfterMovedOrDeleted(e, _currentKey.AsSpan(0, _currentKeyLen))
                        : index.AtOrAfter(e);
                }
            }
            else
            {
                p = index.First();
            }
            return Finish(p);
        }

        public TableOccurrence? Previous(TableOccurrence? before)
        {
            IndexPosition? p;
            if (before?.Entry is { } e)
            {
                IndexPosition? cur = index.Revalidate(e);
                if (cur is { } r && (!_hasCurrentKey || index.KeyEquals(r, _currentKey.AsSpan(0, _currentKeyLen))))
                {
                    p = index.Previous(r);
                }
                else
                {
                    p = _hasCurrentKey
                        ? index.PreviousBeforeMovedOrDeleted(e, _currentKey.AsSpan(0, _currentKeyLen))
                        : index.BeforeDeleted(e);
                }
            }
            else
            {
                p = index.Last();
            }
            return Finish(p);
        }

        public TableOccurrence? NextAfterDeleted(TableOccurrence deleted) =>
            Finish(deleted.Entry is { } e
                ? (_hasCurrentKey ? index.NextAfterMovedOrDeleted(e, _currentKey.AsSpan(0, _currentKeyLen)) : index.AtOrAfter(e))
                : index.First());

        public TableOccurrence? PreviousBeforeDeleted(TableOccurrence deleted) =>
            Finish(PeekPreviousBeforeDeleted(deleted));

        public bool HasPreviousBeforeDeleted(TableOccurrence deleted) =>
            PeekPreviousBeforeDeleted(deleted) is not null;

        private IndexPosition? PeekPreviousBeforeDeleted(TableOccurrence deleted) =>
            deleted.Entry is { } e
                ? (_hasCurrentKey ? index.PreviousBeforeMovedOrDeleted(e, _currentKey.AsSpan(0, _currentKeyLen)) : index.BeforeDeleted(e))
                : index.Last();
    }
}

/// <summary>
/// Landing for a PercentPosition assigned to a table-type recordset in storage order (R-CURSOR-1 CUR-POP, x6bq Open 1).
/// For in-range values (0 &lt;= t &lt; pages where t = percent * pages / 100), quantizes percent via
/// m = trunc(percent * RecordCount / 100), p24 = (m &lt;&lt; 24) / RecordCount, k = (p24 * pages) &gt;&gt; 24,
/// lands on usage-map page max(k - 1, 0) (skipping empty pages forward), and picks live-row rank
/// min((((p24 * (k + 1)) &amp; 0xFFFFFF) * (2 * live + 1)) &gt;&gt; 25, live - 1). Matches ACE across single-page
/// (r-cursor-1b/percent-assign, percent-assign-bounds) and multi-page tables (r-cursor-1-pct/assign-fresh-u,
/// assign-fresh-h, assign-fresh-g, r-cursor-1-pct2, r-cursor-1-pct3, r-cursor-1-pct4, r-cursor-1b/percent-table-pages,
/// r-q63, r-q72-q3, evidence/r-q89-ready-gate/percent-position-multipage-ladder-accdb 06a1fb34c1.a1);
/// t below 0 within one row of the first non-empty page gives the first row, t at or past pages within one row of a
/// non-empty page gives null (last row), and values outside those bounds refuse (3001).
/// </summary>
internal static class StoragePercentLanding
{
    public static RowId? Approximate(ScanNavigator scan, float percent, out CursorFailure? refusal, long recordCount = 0)
    {
        refusal = null;
        if (!float.IsFinite(percent))
        {
            refusal = CursorFailure.OutOfRange;
            return null;
        }
        int pages = scan.PageCount;
        if (pages <= 0)
        {
            refusal = CursorFailure.OutOfRange;
            return null;
        }

        // r-q72-q3 (Big 114p, M 28p) and r-cursor-1b/percent-table-pages: out-of-range bounds anchor on the
        // first non-empty page (M page 0 is empty, page 1 live=8, M -1% -> 3001) and the tightest/last
        // non-empty page (M has a live=1 page so 101% -> accepted, 103.6% -> 3001).
        // BUG-REV-012: avoid O(N) full-table scans on normal in-range assignments (0 <= t <= pages) and clearly
        // out-of-range assignments (t <= -1 or t >= pages + 1); inspect only the target or boundary pages needed.
        double t = percent * (double)pages / 100.0;
        if (t <= -1.0 || t >= pages + 1.0)
        {
            refusal = CursorFailure.OutOfRange;
            return null;
        }
        if (t < 0.0)
        {
            int firstNonEmptyPage = -1;
            int firstNonEmptyLive = 0;
            for (int i = 0; i < pages; i++)
            {
                int? count = scan.LiveCount(i, out TraversalFailure? f);
                if (count is null || f is not null)
                {
                    refusal = CursorFailure.Storage;
                    return null;
                }
                if (count.Value > 0)
                {
                    firstNonEmptyPage = i;
                    firstNonEmptyLive = count.Value;
                    break;
                }
            }
            if (firstNonEmptyPage < 0 || t <= -1.0 / firstNonEmptyLive)
            {
                refusal = CursorFailure.OutOfRange;
                return null;
            }
            RowId? firstRow = scan.RowAtRank(firstNonEmptyPage, 0, out TraversalFailure? fFirst);
            if (fFirst is not null)
            {
                refusal = CursorFailure.Storage;
            }
            return firstRow;
        }
        if (t >= pages)
        {
            if (t == pages)
            {
                for (int i = pages - 1; i >= 0; i--)
                {
                    int? count = scan.LiveCount(i, out TraversalFailure? f);
                    if (count is null || f is not null)
                    {
                        refusal = CursorFailure.Storage;
                        return null;
                    }
                    if (count.Value > 0)
                    {
                        return null;
                    }
                }
                refusal = CursorFailure.OutOfRange;
                return null;
            }
            // pages < t < pages + 1: accepted iff some non-empty page satisfies t < pages + 1 / live
            // (equivalent to t < pages + 1 / minNonEmptyLive).
            for (int i = pages - 1; i >= 0; i--)
            {
                int? count = scan.LiveCount(i, out TraversalFailure? f);
                if (count is null || f is not null)
                {
                    refusal = CursorFailure.Storage;
                    return null;
                }
                if (count.Value > 0 && t < pages + 1.0 / count.Value)
                {
                    return null;
                }
            }
            refusal = CursorFailure.OutOfRange;
            return null;
        }

        // R-CURSOR-1 CUR-POP (x6bq Open 1; r-cursor-1-pct/assign-fresh-u, assign-fresh-h, assign-fresh-g, r-cursor-1-pct2,
        // r-cursor-1-pct3, r-cursor-1-pct4, r-cursor-1b/percent-table-pages, r-q63 MultiT ACCDB/MDB,
        // r-q72-q3 Big & M, evidence/r-q89-ready-gate/percent-position-multipage-ladder-accdb 06a1fb34c1.a1):
        // ACE quantizes percent through m = trunc(percent * RecordCount / 100) and 24-bit fixed point
        // p24 = (m << 24) / RecordCount, selects k = (p24 * pages) >> 24, lands on usage-map page max(k - 1, 0)
        // (skipping empty pages forward), and picks live-row rank min((((p24 * (k + 1)) & 0xFFFFFF) * (2 * live + 1)) >> 25, live - 1).
        int k;
        long p24;
        if (recordCount > 0)
        {
            long m = Math.Clamp((long)Math.Truncate((double)percent * recordCount / 100.0), 0L, recordCount - 1L);
            p24 = (long)(((UInt128)(ulong)m << 24) / (ulong)recordCount);
            k = (int)(((UInt128)(ulong)p24 * (ulong)pages) >> 24);
        }
        else
        {
            p24 = (long)Math.Floor(((double)percent / 100.0) * 16777216.0);
            k = (int)Math.Floor(t);
        }
        int startPage = Math.Max(k - 1, 0);
        int page = startPage;
        int? live = null;
        while (page < pages)
        {
            live = scan.LiveCount(page, out TraversalFailure? f3);
            if (live is null || f3 is not null)
            {
                refusal = CursorFailure.Storage;
                return null;
            }
            if (live.Value > 0)
            {
                break;
            }
            page++;
        }
        if (page >= pages || live is not { } nonZeroLive || nonZeroLive == 0)
        {
            for (int i = startPage - 1; i >= 0; i--)
            {
                int? prevCount = scan.LiveCount(i, out TraversalFailure? fPrev);
                if (prevCount is null || fPrev is not null)
                {
                    refusal = CursorFailure.Storage;
                    return null;
                }
                if (prevCount.Value > 0)
                {
                    return null;
                }
            }
            refusal = CursorFailure.OutOfRange;
            return null;
        }
        long rem24 = (p24 * (k + 1L)) & 0xFFFFFFL;
        int rank = (int)Math.Min((rem24 * (2L * nonZeroLive + 1L)) >> 25, nonZeroLive - 1);
        RowId? row = scan.RowAtRank(page, rank, out TraversalFailure? f4);
        if (f4 is not null)
        {
            refusal = CursorFailure.Storage;
        }
        return row;
    }
}

/// <summary>How a dynaset's population store responded to a Rollback of an explicit transaction level.</summary>
public enum PopulationRollbackKind : byte
{
    /// <summary>No rows were populated or added inside the rolled-back level.</summary>
    NoChange,

    /// <summary>
    /// Depth-1 ACCDB AddNew+Update completed the store and Rollback truncated rows populated inside the level
    /// (r-q24-bookmarks/q5-dyn-big-addnew-begintrans-after-open, r2-q5-dyn-big-begintrans-rollback-detail,
    /// r-def-cat-txn/txn-close-original-recordset-while-clone-holds-level).
    /// </summary>
    Truncated,

    /// <summary>
    /// Depth-1 ACCDB pure-navigation population without AddNew: store was not truncated; only the recorded
    /// r-cursor-1/edit-rollback-opened-before transition (3021 until MoveFirst onto row 0) is known, while the
    /// keyset frontier itself is unrecorded.
    /// </summary>
    PureNavigation,

    /// <summary>
    /// Unrecorded case (opened or requeried inside the rolled-back level, nested BeginTrans, Jet 4 MDB at any size,
    /// empty pre-transaction table, incomplete store, or member in Deleted/DeletedBySibling/BookmarkInvalid across
    /// truncation): store was not truncated and subsequent reads refuse by name.
    /// </summary>
    Unrecorded,
}

/// <summary>
/// Shared population state of a <see cref="PopulationCursor"/> and every clone derived from it (R-CURSOR-1 CUR-LIFE,
/// W-04, II-07 §11): the scan source, occurrence store, snapshot read views, bookmark base and live member list. Owned
/// by its live members through ref-counted attachment so closing the parent or any intermediate clone leaves surviving
/// clones intact (r-cursor-1/life-clone, r-cursor-1b/clone-chain-close-orders, clone-bookmark-sharing).
/// </summary>
internal sealed class PopulationFamily : IDisposable
{
    private sealed class PopulationSavepoint(ExplicitFrame frame, int observedCount)
    {
        public ExplicitFrame Frame { get; } = frame;
        public int ObservedCount { get; } = observedCount;
        public bool HadAddNew { get; set; }
        public bool HadDelete { get; set; }
        public bool HadNestedCommit { get; set; }
    }

    private sealed class EmptyRowSource : IOrderedSource<RowId>, IDisposable
    {
        public static readonly EmptyRowSource Instance = new();
        public RowId? Next(RowId? after) => null;
        public RowId? Previous(RowId? before) => null;
        public void Dispose() { }
    }

    internal static IOrderedSource<RowId> EmptySource => EmptyRowSource.Instance;

    private PageSource _pages;
    private readonly FormatDescriptor _d;
    private readonly TableDefinition _table;
    private ulong _pageCount;
    private readonly bool _forwardOnly;
    private readonly bool _isSnapshot;
    private readonly bool _appendOnly;
    private readonly IComparer<string>? _databaseOrder;
    private uint? _bookmarkBase;
    private bool _snapshotRequeried;
    private bool _bookmarksInvalidatedByDelete;
    private IOrderedSource<RowId> _source;
    private OccurrenceStore<RowId> _store;
    private SnapshotValues? _snapshot;
    private readonly List<PopulationCursor> _members = [];
    private readonly List<PopulationSavepoint> _savepoints = [];
    private ExplicitFrame[] _openFrames = [];
    private ExplicitFrame[] _requeriedInFrames = [];
    private TransactionCoordinator? _coordinator;
    private ExplicitFrame? _lastRollbackFrame;
    private PopulationRollbackKind _lastRollbackKind;
    private string? _lastRollbackDetail;
    private string? _unrecordedRollback;
    private bool _pureNavigationRollback;
    private PopulationCursor? _root;
    private bool _disposed;
    private (int ObservedCount, int DataPageCount, uint[] PageOffsets, byte[] Slots)? _snapshotTempLayoutCache;

    public PopulationFamily(PageSource pages, FormatDescriptor d, TableDefinition table, ulong pageCount, IOrderedSource<RowId> source, bool forwardOnly, uint? bookmarkBase, bool snapshot, bool appendOnly = false, IComparer<string>? databaseOrder = null)
    {
        _pages = pages;
        _d = d;
        _table = table;
        _pageCount = pageCount;
        _forwardOnly = forwardOnly;
        _isSnapshot = snapshot;
        _appendOnly = appendOnly;
        _databaseOrder = databaseOrder;
        _bookmarkBase = bookmarkBase;
        _source = source;
        // Forward-only populates only the rows it reaches (CUR-POP, r-cursor-1/pop-count-forwardonly: 1 at open, 2 after
        // one MoveNext); dynaset and snapshot add their 500-occurrence first-move chunk.
        _store = new OccurrenceStore<RowId>(source, firstMoveChunk: forwardOnly ? 1 : 500);
        _snapshot = snapshot ? new SnapshotValues(pages) : null;
        if (!snapshot && !forwardOnly && pages.Coordinator is { } coordinator)
        {
            _coordinator = coordinator;
            _openFrames = [.. coordinator.Frames];
            coordinator.Register(this);
        }
    }

    public PageSource Pages => _pages;

    public FormatDescriptor Format => _d;

    public TableDefinition Table => _table;

    public bool ForwardOnly => _forwardOnly;

    public bool AppendOnly => _appendOnly;

    public uint? BookmarkBase => _bookmarkBase;

    public bool SnapshotRequeried => _snapshotRequeried;

    public bool BookmarksInvalidatedByDelete => _bookmarksInvalidatedByDelete;

    public OccurrenceStore<RowId> Store => _store;

    public SnapshotValues? Snapshot => _snapshot;

    public PopulationCursor? Root => _root;

    public bool RootAlive => _root is not null && _members.Contains(_root);

    public string? UnrecordedRollback => _unrecordedRollback;

    public bool PureNavigationRollback => _pureNavigationRollback;

    public bool WasRequeriedIn(ExplicitFrame frame) => Array.IndexOf(_requeriedInFrames, frame) >= 0;

    public PopulationRollbackKind RollbackKind(ExplicitFrame frame) =>
        ReferenceEquals(_lastRollbackFrame, frame) ? _lastRollbackKind : PopulationRollbackKind.NoChange;

    public string? RollbackDetail(ExplicitFrame frame) =>
        ReferenceEquals(_lastRollbackFrame, frame) ? _lastRollbackDetail : null;

    /// <summary>True when page 0 positively selects the Jet 4 MDB profile (false for ACCDB or any rejected page 0).</summary>
    public bool IsMdbFile()
    {
        using PinLeaseResult page0 = _pages.Cache.PinLease(0);
        return page0.Succeeded
            && ProfileSelector.Select(page0.Bytes, out FileProfile? profile, _d) == ProfileRefusal.None
            && profile!.Format == FileFormat.Jet4;
    }

    /// <summary>
    /// Computes ACE12's sequential 4096-byte temp data-page packing for a populated 0x0300-class table snapshot
    /// (r-q24-bookmarks/r2-q1-snap-t-beside-big-snapshot 073f0000 / 00420000,
    /// r-q24-bookmarks/r2-q4-dyn-beside-big-snapshot 073f0000).
    /// Returns false for Jet 4 MDB, tables with dropped/LVAL/calculated/unrecorded columns, or rows whose raw body
    /// length cannot be resolved cleanly from the snapshot's stamped views.
    /// </summary>
    public bool TryComputeSnapshotTempPageLayout(RowBinding row, out int dataPageCount, out uint[] pageOffsets, out byte[] slots)
    {
        dataPageCount = 0;
        pageOffsets = [];
        slots = [];
        if (!_isSnapshot || _snapshot is null || _d.PageSize != 4096 || IsMdbFile() || !IsInlineSnapshotPackableTable(_table))
        {
            return false;
        }
        int count = _store.ObservedCount;
        if (count <= 0)
        {
            return false;
        }
        if (_snapshotTempLayoutCache is { } cached && cached.ObservedCount == count)
        {
            dataPageCount = cached.DataPageCount;
            pageOffsets = cached.PageOffsets;
            slots = cached.Slots;
            return true;
        }
        _snapshot.Stamp(_store, row);
        int usable = _d.PageSize - _d.DataPage.SlotBase;
        int slotEntryBytes = _d.DataPage.SlotEntryBytes;
        int slotLimit = _d.DataPage.WriterSlotLimit;
        var offsets = new uint[count];
        var rowSlots = new byte[count];
        uint pageOffset = 0;
        int slot = 0;
        int free = usable;
        for (int i = 0; i < count; i++)
        {
            if (!_snapshot.TryGetRowBodyLength(row, i, _store[i], out int bodyLen))
            {
                return false;
            }
            int needed = bodyLen + slotEntryBytes;
            if (needed <= 0 || needed > usable)
            {
                return false;
            }
            if (slot >= slotLimit || needed > free)
            {
                pageOffset++;
                slot = 0;
                free = usable;
            }
            offsets[i] = pageOffset;
            rowSlots[i] = (byte)slot;
            free -= needed;
            slot++;
        }
        dataPageCount = (int)(pageOffset + 1);
        pageOffsets = offsets;
        slots = rowSlots;
        _snapshotTempLayoutCache = (count, dataPageCount, pageOffsets, slots);
        return true;
    }

    private static bool IsInlineSnapshotPackableTable(TableDefinition table)
    {
        if (table.Columns.Count == 0 || table.Columns.Count != table.ColumnCount || table.Columns.Count != table.MaxColumns)
        {
            return false;
        }
        foreach (ColumnDescriptor c in table.Columns)
        {
            if (c.UsesLongValueStorage || c.CalculatedResultType is not null)
            {
                return false;
            }
            bool supported = c.TypeCode switch
            {
                NativeTypes.Boolean or NativeTypes.Byte or NativeTypes.Integer or NativeTypes.Long
                    or NativeTypes.Currency or NativeTypes.Single or NativeTypes.Double or NativeTypes.DateTime
                    or NativeTypes.Text or NativeTypes.Guid => true,
                NativeTypes.Binary => c.IsFixed,
                _ => false,
            };
            if (!supported)
            {
                return false;
            }
        }
        return true;
    }

    public void Attach(PopulationCursor member, bool isRoot)
    {
        if (isRoot)
        {
            _root = member;
        }
        _members.Add(member);
    }

    public void Detach(PopulationCursor member)
    {
        _members.Remove(member);
        if (_members.Count == 0)
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _coordinator?.Unregister(this);
        _coordinator = null;
        _savepoints.Clear();
        (_source as IDisposable)?.Dispose();
        _snapshot?.Dispose();
        _snapshot = null;
    }

    /// <summary>Record that AddNew+Update registered a row in the innermost active explicit transaction level.</summary>
    internal void MarkAddNewInCurrentLevel()
    {
        if (_savepoints.Count > 0)
        {
            _savepoints[^1].HadAddNew = true;
        }
    }

    /// <summary>
    /// Snapshot the current keyset population frontier when an explicit transaction level begins
    /// (R-CURSOR-1 CUR-POP; r-q24-bookmarks/q5-dyn-big-addnew-begintrans-after-open, r2-q5-dyn-big-begintrans-rollback-detail).
    /// </summary>
    internal void OnTransactionBegin(ExplicitFrame frame)
    {
        if (!_disposed)
        {
            _savepoints.Add(new PopulationSavepoint(frame, _store.ObservedCount));
        }
    }

    /// <summary>Keep all occurrences populated inside <paramref name="frame"/> on CommitTrans (q5-dyn-big-addnew-unmoved-begintrans).</summary>
    internal void OnTransactionCommit(ExplicitFrame frame)
    {
        if (_savepoints.Count > 0 && ReferenceEquals(_savepoints[^1].Frame, frame))
        {
            PopulationSavepoint popped = _savepoints[^1];
            _savepoints.RemoveAt(_savepoints.Count - 1);
            if (_savepoints.Count > 0 && (popped.HadAddNew || popped.HadNestedCommit || _store.ObservedCount > popped.ObservedCount))
            {
                _savepoints[^1].HadNestedCommit = true;
            }
        }
    }

    /// <summary>
    /// Revert occurrences populated inside <paramref name="frame"/> on Rollback only for the recorded case: depth-1
    /// AddNew+Update on a non-empty ACCDB dynaset whose store became complete, with no member in Deleted,
    /// DeletedBySibling or BookmarkInvalid (r-q24-bookmarks/q5-dyn-big-addnew-begintrans-after-open,
    /// r2-q5-dyn-big-begintrans-rollback-detail, r-def-cat-txn/txn-close-original-recordset-while-clone-holds-level).
    /// Every other case (opened/requeried inside the level, nested BeginTrans, Jet 4 MDB at any size, empty
    /// pre-transaction table, pure navigation without AddNew, incomplete store, or Deleted/BookmarkInvalid members)
    /// leaves the store untruncated and records its refusal detail so callers refuse by name instead of guessing.
    /// </summary>
    internal void OnTransactionRollback(ExplicitFrame frame)
    {
        if (_disposed)
        {
            return;
        }
        foreach (PopulationCursor member in _members)
        {
            member.UnbindRow();
        }
        if (Array.IndexOf(_openFrames, frame) >= 0)
        {
            SetRollback(frame, PopulationRollbackKind.Unrecorded, "a dynaset opened inside a rolled-back transaction (not recorded; R-CURSOR-1 CUR-POP Open)");
            return;
        }
        if (Array.IndexOf(_requeriedInFrames, frame) >= 0)
        {
            SetRollback(frame, PopulationRollbackKind.Unrecorded, "a dynaset requeried inside a rolled-back transaction (not recorded; R-CURSOR-1 CUR-POP Open)");
            return;
        }
        if (_savepoints.Count == 0 || !ReferenceEquals(_savepoints[^1].Frame, frame))
        {
            return;
        }
        PopulationSavepoint sp = _savepoints[^1];
        _savepoints.RemoveAt(_savepoints.Count - 1);
        int savedCount = sp.ObservedCount;
        int beforeCount = _store.ObservedCount;
        bool populatedInLevel = beforeCount > savedCount;
        if (!populatedInLevel && !sp.HadAddNew && !sp.HadDelete && !sp.HadNestedCommit)
        {
            SetRollback(frame, PopulationRollbackKind.NoChange, null);
            return;
        }
        if (sp.HadDelete)
        {
            SetRollback(frame, PopulationRollbackKind.Unrecorded, "keyset rollback after a cursor Delete inside the rolled-back transaction (not recorded; R-CURSOR-1 CUR-POP Open)");
            return;
        }
        if (frame.Level > 1 && !(frame.Level == 2 && sp.HadAddNew && !IsMdbFile() && !_table.Columns.Any(static c => c.IsAutoNumber)))
        {
            SetRollback(frame, PopulationRollbackKind.Unrecorded, $"keyset population rollback at nested transaction level {frame.Level} (not recorded; R-CURSOR-1 CUR-POP Open)");
            return;
        }
        if (sp.HadNestedCommit)
        {
            SetRollback(frame, PopulationRollbackKind.Unrecorded, "keyset population rollback after an inner CommitTrans (not recorded; R-CURSOR-1 CUR-POP Open)");
            return;
        }
        if (IsMdbFile())
        {
            SetRollback(frame, PopulationRollbackKind.Unrecorded, "keyset rollback on a Jet 4 MDB dynaset (not recorded; R-CURSOR-1 CUR-POP Open)");
            return;
        }
        if (savedCount == 0)
        {
            SetRollback(frame, PopulationRollbackKind.Unrecorded, "keyset rollback on a dynaset over an empty pre-transaction table (not recorded; R-CURSOR-1 CUR-POP Open)");
            return;
        }
        if (!sp.HadAddNew)
        {
            // Pure navigation without AddNew: do not truncate. Still transition members sitting on an ordinal
            // populated inside the level so r-cursor-1/edit-rollback-opened-before can answer 3021 until MoveFirst
            // while refusing any frontier-exposing operation by name.
            SetRollback(frame, PopulationRollbackKind.PureNavigation, "keyset population by navigation without AddNew across Rollback (not recorded; R-CURSOR-1 CUR-POP Open)");
            foreach (PopulationCursor member in _members)
            {
                member.MarkRolledBackIfPast(savedCount);
            }
            return;
        }
        if (!_store.Complete)
        {
            SetRollback(frame, PopulationRollbackKind.Unrecorded, "keyset rollback on an incomplete dynaset store (not recorded; R-CURSOR-1 CUR-POP Open)");
            return;
        }
        foreach (PopulationCursor member in _members)
        {
            if (member.PositionTag is PositionTag.Deleted or PositionTag.DeletedBySibling or PositionTag.BookmarkInvalid)
            {
                SetRollback(frame, PopulationRollbackKind.Unrecorded, $"keyset truncation rollback with a cursor in {member.PositionTag} (not recorded; R-CURSOR-1 CUR-POP Open)");
                return;
            }
        }
        if (populatedInLevel)
        {
            _store.TruncateTo(savedCount);
        }
        SetRollback(frame, PopulationRollbackKind.Truncated, null);
        foreach (PopulationCursor member in _members)
        {
            member.MarkRolledBackIfPast(savedCount);
        }
    }

    private void SetRollback(ExplicitFrame frame, PopulationRollbackKind kind, string? detail)
    {
        _lastRollbackFrame = frame;
        _lastRollbackKind = kind;
        _lastRollbackDetail = detail;
        if (kind == PopulationRollbackKind.Unrecorded && detail is not null)
        {
            _unrecordedRollback = detail;
        }
        else if (kind == PopulationRollbackKind.PureNavigation)
        {
            _pureNavigationRollback = true;
        }
    }

    /// <summary>
    /// Remove the deleted row from the shared store and update every live member: the deleter enters Deleted, siblings
    /// on the same row enter DeletedBySibling (3167 on read, Move(0) succeeds: r-fix-cursor-dao/clone-write-visibility-same-row;
    /// AbsolutePosition kept at the deleted ordinal while in range, RecordCount drops by 1, MoveNext/MovePrevious step
    /// to neighbours: r-def-cursor-dao/delete-by-other-cursor-current-row), and siblings on other rows keep pointing to
    /// their live row in the store (r-cursor-1b/clone-write-visibility). Keyset bookmarks are invalidated until Requery
    /// because ACE's bookmark stability across cursor Deletes is not recorded.
    /// </summary>
    public void OnRowDeleted(PopulationCursor deleter, int ordinal)
    {
        _bookmarksInvalidatedByDelete = true;
        foreach (PopulationSavepoint sp in _savepoints)
        {
            sp.HadDelete = true;
        }
        _snapshot?.Remove(ordinal);
        _store.RemoveAt(ordinal);
        foreach (PopulationCursor member in _members)
        {
            if (ReferenceEquals(member, deleter))
            {
                member.DeletedOwnRow();
            }
            else
            {
                member.SiblingDeletedRow(ordinal);
            }
        }
    }

    /// <summary>
    /// Re-open the underlying scan, reset the shared occurrence store and snapshot views, and reposition every live
    /// family member (r-cursor-1b/requery-types-state, requery-family, clone-write-visibility,
    /// r-fix-cursor-dao/clone-write-visibility-same-row, r-cursor-1/life-requery, pop-visibility-snapshot,
    /// r-q2-cursor-dao/id-bookmark-requery-populated): dynasets preserve their bookmark base (0x0200), while snapshots
    /// either adopt the caller's reacquired temp-slot base (r-q24-bookmarks/q1f-snap-w-requery-with-dynaset,
    /// r-q24-bookmarks/q1f-snap-w-requery-alone-then-dynaset, r-q24-bookmarks/r2-q1-requery-partial-close,
    /// r-cursor-1/life-requery: 0x0600 -> 0x0300) or clear it when called without one; when the original calls Requery it
    /// lands on row 1 (or Empty) and siblings enter Requeried; when a clone calls Requery in a 2-member family the original
    /// lands on row 1 and the calling clone enters CloneRequeried (BOF=True, EOF=True).
    /// </summary>
    public bool Requery(PopulationCursor caller, PageSource? newSource, ulong? pageCount, out TraversalFailure? failure, bool updateBookmarkBase = false, uint? newBookmarkBase = null)
    {
        if (!RootAlive)
        {
            failure = new TraversalFailure("NotModelled.CloneRequeryAfterParentClose: Requery on a clone whose original cursor is already disposed", null);
            return false;
        }
        if (_isSnapshot && _members.Count > 1)
        {
            failure = new TraversalFailure("NotModelled.SnapshotCloneRequery: Requery on a snapshot with live clones (not recorded)", null);
            return false;
        }
        if (!ReferenceEquals(caller, _root) && _members.Count >= 3)
        {
            failure = new TraversalFailure("NotModelled.CloneRequeryThreeOrMoreMembers: Requery on a clone with 3 or more live family members (not recorded)", null);
            return false;
        }
        PageSource pages = newSource ?? _pages;
        ulong extent = PageAllocator.ExtentOf(pages.Cache, Math.Max(pageCount ?? _pageCount, pages.Cache.KnownExtentPages), pages.Overlay);
        IOrderedSource<RowId>? newScanSource = OpenSource(pages, _d, _table, extent, _forwardOnly, _isSnapshot, _appendOnly, _databaseOrder, out failure);
        if (newScanSource is null)
        {
            return false;
        }
        var newStore = new OccurrenceStore<RowId>(newScanSource, firstMoveChunk: _forwardOnly ? 1 : 500);
        if (_members.Count > 1 && newStore.Next(null) is null)
        {
            (newScanSource as IDisposable)?.Dispose();
            failure = new TraversalFailure("NotModelled.CloneRequeryEmptyTable: Requery with live clones when the requeried table is empty (not recorded)", null);
            return false;
        }
        bool pagesChanged = !pages.SameSource(_pages);
        if (pagesChanged && !_isSnapshot && !_forwardOnly && !ReferenceEquals(_coordinator, pages.Coordinator))
        {
            _coordinator?.Unregister(this);
            _coordinator = pages.Coordinator;
            _coordinator?.Register(this);
        }
        _pages = pages;
        _pageCount = extent;
        (_source as IDisposable)?.Dispose();
        _source = newScanSource;
        _store = newStore;
        _savepoints.Clear();
        _requeriedInFrames = _coordinator is { Depth: > 0 } c ? [.. c.Frames] : [];
        _lastRollbackFrame = null;
        _lastRollbackKind = PopulationRollbackKind.NoChange;
        _lastRollbackDetail = null;
        _unrecordedRollback = null;
        _pureNavigationRollback = false;
        _bookmarksInvalidatedByDelete = false;
        if (_isSnapshot)
        {
            // GetBookmark uses the reacquired base (r-cursor-1/life-requery, r-q24-bookmarks/q1f-snap-w-requery-with-dynaset,
            // r-q24-bookmarks/r2-q1-requery-partial-close); Bookmark put on a snapshot after Requery is not recorded, so
            // _snapshotRequeried stays true to gate SetBookmark. Direct ISAM Requery without an allocator clears the base.
            _bookmarkBase = updateBookmarkBase ? newBookmarkBase : null;
            _snapshotRequeried = true;
        }
        _snapshot?.Dispose();
        _snapshot = _isSnapshot ? new SnapshotValues(pages) : null;
        _snapshotTempLayoutCache = null;

        bool callerIsRoot = ReferenceEquals(caller, _root);
        foreach (PopulationCursor member in _members)
        {
            if (pagesChanged)
            {
                member.RebindRow(pages);
            }
            if (callerIsRoot)
            {
                if (ReferenceEquals(member, caller))
                {
                    member.ResetForRequery(_store);
                }
                else
                {
                    member.MarkSiblingRequeried(_store);
                }
            }
            else if (ReferenceEquals(member, _root))
            {
                member.ResetForRequery(_store);
            }
            else
            {
                member.MarkCloneRequeried(_store);
            }
        }
        _snapshot?.Stamp(_store, caller.Row);
        return true;
    }

    /// <summary>
    /// Open the ordered row source for a table-opened dynaset, snapshot or forward-only cursor
    /// (R-CURSOR-1 CUR-POP, PAR-ORDER; r-q14-dynaset-order, r-par-1/order-recordset-types,
    /// r-cursor-1b/percent-partial-population #31, r-q2-cursor-dao/id-bookmark-number-map #61):
    /// Snapshot and ForwardOnly use storage order; AppendOnly yields no existing rows; live keyset Dynasets
    /// follow the PK or best single-column index when >= 2 rows exist.
    /// </summary>
    internal static IOrderedSource<RowId>? OpenSource(
        PageSource pages,
        FormatDescriptor d,
        TableDefinition table,
        ulong pageCount,
        bool forwardOnly,
        bool snapshot,
        bool appendOnly,
        IComparer<string>? databaseOrder,
        out TraversalFailure? failure)
    {
        if (appendOnly)
        {
            failure = null;
            return EmptySource;
        }
        ScanNavigator? scan = ScanNavigator.Open(pages, d, table, pageCount, out failure);
        if (scan is null)
        {
            return null;
        }
        if (snapshot || forwardOnly || table.PhysicalIndexes.Count == 0 || table.LogicalIndexes.Count == 0)
        {
            return new ScanSource(scan);
        }
        RowId? firstRow = scan.Next(null, out failure);
        if (failure is not null)
        {
            scan.Dispose();
            return null;
        }
        if (firstRow is null)
        {
            return new ScanSource(scan);
        }
        RowId? secondRow = scan.Next(firstRow, out failure);
        if (failure is not null)
        {
            scan.Dispose();
            return null;
        }
        if (secondRow is null)
        {
            return new ScanSource(scan);
        }
        if (!SelectDynasetIndex(pages, d, table, databaseOrder, out IndexNavigator? indexNav, out failure))
        {
            scan.Dispose();
            return null;
        }
        if (indexNav is not null)
        {
            scan.Dispose();
            return new IndexRowSource(indexNav);
        }
        return new ScanSource(scan);
    }

    private static bool SelectDynasetIndex(
        PageSource pages,
        FormatDescriptor d,
        TableDefinition table,
        IComparer<string>? databaseOrder,
        out IndexNavigator? chosen,
        out TraversalFailure? failure)
    {
        chosen = null;
        failure = null;
        IndexDescriptorRules idxRules = d.IndexDescriptor;
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (li.IndexType == idxRules.PrimaryKeyType && table.PhysicalOf(li) is { } pkPhys)
            {
                if (pkPhys.IgnoreNulls(idxRules))
                {
                    failure = new TraversalFailure("NotModelled.DynasetOrder.IgnoreNullsIndex: unordered dynaset over an IgnoreNulls primary key index", null);
                    return false;
                }
                if (pkPhys.RootPage == 0)
                {
                    failure = new TraversalFailure("NotModelled.DynasetOrder: the row order of an unordered dynaset (index unavailable)", null);
                    return false;
                }
                chosen = new IndexNavigator(pages, d, pkPhys, table.FirstPage);
                return true;
            }
        }
        var candidates = new List<(LogicalIndex Logical, PhysicalIndex Physical)>();
        foreach (LogicalIndex li in table.LogicalIndexes)
        {
            if (table.PhysicalOf(li) is not { } pi)
            {
                continue;
            }
            if (pi.Columns.Count > 1)
            {
                failure = new TraversalFailure("NotModelled.DynasetOrder.CompoundIndex: unordered dynaset index selection with a compound index (Open: qualified.md R-CURSOR-1 CUR-POP, PAR-ORDER)", null);
                return false;
            }
            if (pi.IgnoreNulls(idxRules))
            {
                failure = new TraversalFailure("NotModelled.DynasetOrder.IgnoreNullsIndex: unordered dynaset index selection with an IgnoreNulls index", null);
                return false;
            }
            if (pi.RootPage == 0)
            {
                failure = new TraversalFailure("NotModelled.DynasetOrder: the row order of an unordered dynaset (index unavailable)", null);
                return false;
            }
            candidates.Add((li, pi));
        }
        if (candidates.Count == 0)
        {
            return true;
        }
        if (candidates.Count == 1)
        {
            chosen = new IndexNavigator(pages, d, candidates[0].Physical, table.FirstPage);
            return true;
        }
        var navByPhys = new Dictionary<int, IndexNavigator>();
        var trueDistinctByPhys = new Dictionary<int, long>();
        foreach ((LogicalIndex _, PhysicalIndex pi) in candidates)
        {
            if (navByPhys.ContainsKey(pi.Number))
            {
                continue;
            }
            var nav = new IndexNavigator(pages, d, pi, table.FirstPage);
            if (!CountDistinctKeys(nav, out long trueDistinct, out failure))
            {
                return false;
            }
            navByPhys[pi.Number] = nav;
            trueDistinctByPhys[pi.Number] = trueDistinct;
        }
        var unique = candidates.Where(c => c.Physical.Unique(idxRules)).ToList();
        if (unique.Count > 0 && unique.Count < candidates.Count)
        {
            long bestUniqueTrue = unique.Max(c => trueDistinctByPhys[c.Physical.Number]);
            long bestUniqueCounter = unique.Max(c => c.Physical.UniqueEntryCount);
            foreach ((LogicalIndex _, PhysicalIndex pi) in candidates)
            {
                if (!pi.Unique(idxRules) && (trueDistinctByPhys[pi.Number] > bestUniqueTrue || pi.UniqueEntryCount > bestUniqueCounter))
                {
                    failure = new TraversalFailure("NotModelled.DynasetOrder.UniqueVsHigherDistinct: a unique index competes with a non-unique index having more distinct keys (Open: qualified.md R-CURSOR-1 CUR-POP, PAR-ORDER)", null);
                    return false;
                }
            }
            // evidence/r-q109-ready-gate/vba-dao-ado-idioms-and-recordcount-matrix-accdb-mdb (765275189b.a1 calls 274..275 ACCDB, 692..693 MDB):
            // a single unique index (UX) wins over an equally distinct non-unique index (IX) even when rows were inserted after CREATE INDEX.
            candidates = unique;
        }
        if (candidates.Count == 1)
        {
            chosen = navByPhys[candidates[0].Physical.Number];
            return true;
        }
        foreach ((LogicalIndex _, PhysicalIndex pi) in candidates)
        {
            if (pi.EntryCount > 0 && pi.UniqueEntryCount != trueDistinctByPhys[pi.Number])
            {
                failure = new TraversalFailure("NotModelled.DynasetOrder.DistinctCountMetric: index built after rows with stale DistinctCount counter (Open: qualified.md R-CURSOR-1 CUR-POP, PAR-ORDER)", null);
                return false;
            }
        }
        (LogicalIndex Logical, PhysicalIndex Physical) byCounter = PickBestDynasetIndex(candidates, c => c.Physical.UniqueEntryCount, databaseOrder, out bool counterDisagrees);
        (LogicalIndex Logical, PhysicalIndex Physical) byTrue = PickBestDynasetIndex(candidates, c => trueDistinctByPhys[c.Physical.Number], databaseOrder, out bool trueDisagrees);
        if (counterDisagrees || trueDisagrees)
        {
            failure = new TraversalFailure("NotModelled.DynasetOrder.NameTieBreakCollation: ordinal and database General sort order tied index names differently (Open: qualified.md R-CURSOR-1 CUR-POP, PAR-ORDER)", null);
            return false;
        }
        if (byCounter.Physical.Number != byTrue.Physical.Number)
        {
            failure = new TraversalFailure("NotModelled.DynasetOrder.DistinctCountMetric: DistinctCount counter and true distinct key count select different indexes (Open: qualified.md R-CURSOR-1 CUR-POP, PAR-ORDER)", null);
            return false;
        }
        chosen = navByPhys[byTrue.Physical.Number];
        return true;
    }

    private static (LogicalIndex Logical, PhysicalIndex Physical) PickBestDynasetIndex(
        List<(LogicalIndex Logical, PhysicalIndex Physical)> candidates,
        Func<(LogicalIndex Logical, PhysicalIndex Physical), long> scoreOf,
        IComparer<string>? databaseOrder,
        out bool collationDisagrees)
    {
        collationDisagrees = false;
        long bestScore = candidates.Max(scoreOf);
        var tied = new List<(LogicalIndex Logical, PhysicalIndex Physical)>();
        foreach ((LogicalIndex Logical, PhysicalIndex Physical) c in candidates)
        {
            if (scoreOf(c) == bestScore)
            {
                tied.Add(c);
            }
        }
        (LogicalIndex Logical, PhysicalIndex Physical) best = tied[0];
        for (int i = 1; i < tied.Count; i++)
        {
            if (string.Compare(tied[i].Logical.Name, best.Logical.Name, StringComparison.OrdinalIgnoreCase) > 0)
            {
                best = tied[i];
            }
        }
        if (tied.Count > 1)
        {
            for (int i = 0; i < tied.Count; i++)
            {
                for (int j = i + 1; j < tied.Count; j++)
                {
                    if (CollationMayDisagree(tied[i].Logical.Name, tied[j].Logical.Name, databaseOrder))
                    {
                        collationDisagrees = true;
                        return best;
                    }
                }
            }
        }
        return best;
    }

    private static bool CollationMayDisagree(string a, string b, IComparer<string>? databaseOrder)
    {
        if (databaseOrder is null)
        {
            return true;
        }
        int ord = Math.Sign(string.Compare(a, b, StringComparison.OrdinalIgnoreCase));
        if (databaseOrder is TextCollation textOrder)
        {
            return !textOrder.TryCompare(a, b, out int cmp) || ord != Math.Sign(cmp);
        }
        try
        {
            return ord != Math.Sign(databaseOrder.Compare(a, b));
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static bool CountDistinctKeys(IndexNavigator nav, out long count, out TraversalFailure? failure)
    {
        count = 0;
        failure = null;
        byte[]? previous = null;
        for (IndexPosition? at = nav.First(); at is { } p; at = nav.Next(p))
        {
            byte[]? key = nav.KeyBytes(p);
            if (key is null)
            {
                break;
            }
            if (previous is null || !previous.AsSpan().SequenceEqual(key))
            {
                count++;
                previous = key;
            }
        }
        if (nav.LastFailure is { } navFailure)
        {
            failure = navFailure;
            return false;
        }
        return true;
    }
}

/// <summary>
/// A dynaset or snapshot over one table (W-04/cursor-algorithms over the actual cache): the occurrence store with the
/// observed population frontier over the storage-order scan (R-CURSOR-1 CUR-POP: 1 at open, 501 after the first MoveNext,
/// exactly to a row reached beyond the frontier, complete after MoveLast), the qualified movement rules (CUR-POS), and
/// forward-only's restricted subset. Its bookmark is the occurrence's keyset ordinal on the dynaset or snapshot base
/// (<see cref="KeysetBookmark"/>, CUR-ID). A dynaset reads its rows' current values; what a snapshot shows of a change
/// published after it opened is <see cref="SnapshotValues"/>' (qualified.md CUR-POP). Clones share one
/// <see cref="PopulationFamily"/> so population, bookmarks and mutations stay coherent across the family (CUR-LIFE).
/// </summary>
public sealed class PopulationCursor : IRecordCursor, IRowPositioned, IMutableCursor
{
    private readonly PopulationFamily _family;
    private readonly PositionState<int> _position;
    private readonly RowBinding _row;
    private bool _bookmarkInvalidAnchorDeleted;
    private bool _disposed;

    private PopulationCursor(PopulationFamily family, bool isRoot)
    {
        _family = family;
        Table = family.Table;
        _row = new RowBinding(family.Pages, family.Format, family.Table);
        _position = new PositionState<int>(family.Store, family.ForwardOnly);
        family.Attach(this, isRoot);
        family.Snapshot?.Stamp(family.Store, _row);
    }

    internal RowBinding Row => _row;

    public TableDefinition Table { get; }

    /// <summary>
    /// Open a dynaset, snapshot or forward-only cursor. <paramref name="bookmarkBase"/> numbers its bookmarks
    /// (<see cref="KeysetBookmark"/>); null where ACE's base is not identified, and the bookmarks are then NotObserved.
    /// </summary>
    public static PopulationCursor? Open(PageSource cache, FormatDescriptor d, TableDefinition table, ulong pageCount, bool forwardOnly, out TraversalFailure? failure, uint? bookmarkBase = KeysetBookmark.FirstBase, bool snapshot = false, bool appendOnly = false, IComparer<string>? databaseOrder = null)
    {
        IOrderedSource<RowId>? source = PopulationFamily.OpenSource(cache, d, table, pageCount, forwardOnly, snapshot, appendOnly, databaseOrder, out failure);
        if (source is null)
        {
            return null;
        }
        var family = new PopulationFamily(cache, d, table, pageCount, source, forwardOnly, bookmarkBase, snapshot, appendOnly, databaseOrder);
        return new PopulationCursor(family, isRoot: true);
    }

    /// <summary>
    /// Create a clone sharing this cursor's population, bookmarks and snapshot views, positioned at row 1 (or Empty),
    /// without advancing the population frontier (r-cursor-1/life-clone, r-cursor-1b/clone-by-type-and-properties).
    /// Returns null on a forward-only cursor (3219 at the DAO layer).
    /// </summary>
    public PopulationCursor? Clone() => ForwardOnly ? null : new PopulationCursor(_family, isRoot: false);

    /// <summary>
    /// Re-run the scan and reset the shared population (r-cursor-1b/requery-types-state, requery-family,
    /// r-cursor-1/pop-visibility-snapshot, r-def-cursor-dao/prov-heap-duplicate-rows).
    /// </summary>
    public bool Requery(out TraversalFailure? failure, PageSource? source = null, ulong? pageCount = null) =>
        _family.Requery(this, source, pageCount, out failure);

    /// <summary>
    /// Re-run the scan, reset the shared population, and set a snapshot's reacquired bookmark base
    /// (r-q24-bookmarks/q1f-snap-w-requery-with-dynaset, r-q24-bookmarks/q1f-snap-w-requery-alone-then-dynaset,
    /// r-q24-bookmarks/r2-q1-requery-partial-close, r-cursor-1/life-requery).
    /// </summary>
    public bool Requery(uint? bookmarkBase, out TraversalFailure? failure, PageSource? source = null, ulong? pageCount = null) =>
        _family.Requery(this, source, pageCount, out failure, updateBookmarkBase: true, newBookmarkBase: bookmarkBase);

    /// <summary>Current keyset bookmark base of this family, or null when unrecorded or cleared.</summary>
    public uint? BookmarkBase => _family.BookmarkBase;

    /// <summary>Current position tag for DAO-level named refusals.</summary>
    public PositionTag PositionTag => _position.Tag;

    /// <summary>True after this clone itself called Requery (BOF=True, EOF=True; further operations are not recorded).</summary>
    public bool IsCloneRequeried => _position.Tag == PositionTag.CloneRequeried;

    /// <summary>True when this cursor is a clone whose original cursor has already been disposed.</summary>
    public bool IsCloneOfClosedParent => !ReferenceEquals(this, _family.Root) && !_family.RootAlive;

    /// <summary>True on a snapshot after Requery; Bookmark put on a requeried snapshot is not recorded (r-cursor-1/life-requery).</summary>
    public bool IsSnapshotRequeried => _family.SnapshotRequeried;

    /// <summary>True after a row was deleted from this family's store, invalidating keyset bookmarks until Requery.</summary>
    public bool BookmarksInvalidatedByDelete => _family.BookmarksInvalidatedByDelete;

    /// <summary>True when this cursor sits on a sibling-deleted row whose ordinal is now past the populated count (unrecorded AbsolutePosition).</summary>
    public bool IsDeletedBySiblingOutOfRange => _position.DeletedBySiblingAnchor is int anchor && anchor >= _family.Store.ObservedCount;

    /// <summary>True when this cursor was in BookmarkInvalid and a sibling deleted the remembered anchor row.</summary>
    public bool IsBookmarkInvalidAnchorDeleted => _bookmarkInvalidAnchorDeleted && _position.Tag == PositionTag.BookmarkInvalid;

    /// <summary>True when the family has populated past the initial 1-row frontier without completing the scan (e.g. RecordCount 501).</summary>
    public bool IsPartiallyPopulated => !_family.Store.Complete && _family.Store.ObservedCount > 1;

    /// <summary>True when the family has completed scanning all rows (e.g. after MoveLast or full traversal).</summary>
    public bool IsFullyPopulated => _family.Store.Complete;

    /// <summary>
    /// Computes ACE12 temp-DB data-page packing for a 0x0300-class table snapshot starting at
    /// <paramref name="firstDataPage"/> (r-q24-bookmarks/r2-q1-snap-t-beside-big-snapshot,
    /// r-q24-bookmarks/r2-q4-dyn-beside-big-snapshot).
    /// </summary>
    public bool TryComputeSnapshotTempPageLayout(uint firstDataPage, out int dataPageCount, out RowId? currentTempLocator)
    {
        currentTempLocator = null;
        if (!_family.TryComputeSnapshotTempPageLayout(_row, out dataPageCount, out uint[] pageOffsets, out byte[] slots))
        {
            return false;
        }
        if (_position.Current is int ord && ord >= 0 && ord < pageOffsets.Length)
        {
            currentTempLocator = new RowId(firstDataPage + pageOffsets[ord], slots[ord]);
        }
        return true;
    }

    /// <summary>Non-null refusal detail when a Rollback left this family in an unrecorded state.</summary>
    public string? UnrecordedRollback => _family.UnrecordedRollback;

    /// <summary>Outcome of rolling back <paramref name="frame"/> on this family's keyset population.</summary>
    public PopulationRollbackKind RollbackKind(ExplicitFrame frame) => _family.RollbackKind(frame);

    /// <summary>Named refusal detail when rolling back <paramref name="frame"/> entered an unrecorded or pure-navigation state.</summary>
    public string? RollbackDetail(ExplicitFrame frame) => _family.RollbackDetail(frame);

    /// <summary>True when Requery ran on this family while <paramref name="frame"/> was open.</summary>
    public bool WasRequeriedIn(ExplicitFrame frame) => _family.WasRequeriedIn(frame);

    /// <summary>True when page 0 positively selects the Jet 4 MDB profile (false for ACCDB or any rejected page 0).</summary>
    public bool IsMdbFile => _family.IsMdbFile();

    private bool _findRetainedBof;
    private bool _findRetainedEof;

    public bool Bof => _position.Bof || _findRetainedBof;

    public bool Eof => _position.Eof || _findRetainedEof;

    public bool NoMatch => _position.NoMatch;

    /// <summary>True when the cursor has no live rows (empty table/set).</summary>
    public bool IsEffectivelyEmpty => _position.Tag == PositionTag.Empty && _family.Store.Next(null) is null;

    /// <summary>True when a directional Find has at least one candidate row to inspect.</summary>
    public bool HasFindCandidates(FindDirection direction)
    {
        if (IsEffectivelyEmpty)
        {
            return false;
        }
        OccurrenceStore<RowId> store = _family.Store;
        return direction switch
        {
            FindDirection.First or FindDirection.Last => store.Next(null) is not null,
            FindDirection.Next => _position.Tag switch
            {
                PositionTag.At => store.Next(_position.Current) is not null,
                PositionTag.Deleted when _position.DeletedAnchor is int da => store.NextAfterDeleted(da) is not null,
                _ => false,
            },
            _ => _position.Tag switch
            {
                PositionTag.At => store.Previous(_position.Current) is not null,
                PositionTag.Deleted when _position.DeletedAnchor is int da => store.PreviousBeforeDeleted(da) is not null,
                _ => false,
            },
        };
    }

    /// <summary>The occurrences populated so far (CUR-POP).</summary>
    public long RecordCount => _family.Store.ObservedCount;

    internal void EnsurePopulatedOnPendingEdit() => _family.Store.EnsureFirstChunk();

    private RowId? CurrentRoot => _position.Current is int ordinal ? _family.Store[ordinal] : null;

    public RowId? CurrentRow => CurrentRoot;

    public bool ForwardOnly => _position.ForwardOnly;

    /// <summary>
    /// The zero-based ordinal of the current occurrence (DAO AbsolutePosition), the pre-failure ordinal after a rejected
    /// Bookmark assignment (r-q2-cursor-dao/id-bookmark-requery-populated), or the deleted row's ordinal after a sibling
    /// delete — including when the sibling deleted the last populated row (r-def-cursor-dao/delete-by-other-cursor-current-row;
    /// r-q53-conv-abspos-subq-loc/abspos-delete-edit-accdb, abspos-delete-edit-mdb call 112: ordinal 5 at RecordCount 5), or null without a current row.
    /// </summary>
    public int? Ordinal => _position.Current
        ?? _position.BookmarkInvalidAnchor
        ?? _position.DeletedBySiblingAnchor;

    public void OnRowDeleted()
    {
        if (_position.Current is int ordinal)
        {
            _family.OnRowDeleted(this, ordinal);
        }
    }

    internal void DeletedOwnRow()
    {
        _findRetainedBof = false;
        _findRetainedEof = false;
        _row.Unbind();
        _position.MarkDeleted();
    }

    internal void SiblingDeletedRow(int deletedOrdinal)
    {
        if (_position.Tag == PositionTag.At && _position.Current == deletedOrdinal)
        {
            _findRetainedBof = false;
            _findRetainedEof = false;
            _row.Unbind();
            _position.MarkDeletedBySibling();
        }
        else if (_position.Tag == PositionTag.BookmarkInvalid && _position.BookmarkInvalidAnchor == deletedOrdinal)
        {
            _position.ClearBookmarkInvalidAnchor();
            _bookmarkInvalidAnchorDeleted = true;
        }
        else
        {
            _position.AdjustAfterRemove(i => i > deletedOrdinal ? i - 1 : i);
        }
    }

    internal void ResetForRequery(OccurrenceStore<RowId> store)
    {
        _bookmarkInvalidAnchorDeleted = false;
        _findRetainedBof = false;
        _findRetainedEof = false;
        _row.Unbind();
        _position.ResetForRequery(store);
    }

    internal void MarkSiblingRequeried(OccurrenceStore<RowId> store)
    {
        _bookmarkInvalidAnchorDeleted = false;
        _findRetainedBof = false;
        _findRetainedEof = false;
        _row.Unbind();
        _position.MarkRequeried(store);
    }

    internal void MarkCloneRequeried(OccurrenceStore<RowId> store)
    {
        _bookmarkInvalidAnchorDeleted = false;
        _findRetainedBof = false;
        _findRetainedEof = false;
        _row.Unbind();
        _position.MarkCloneRequeried(store);
    }

    internal void RebindRow(PageSource pages) => _row.Rebind(pages);

    internal void UnbindRow() => _row.Unbind();

    internal void MarkRolledBackIfPast(int savedCount)
    {
        if (_position.Tag == PositionTag.At && _position.Current is int ord && ord >= savedCount)
        {
            _bookmarkInvalidAnchorDeleted = false;
            _findRetainedBof = false;
            _findRetainedEof = false;
            _position.MarkRolledBackNoCurrent();
        }
    }

    /// <summary>
    /// Register a row inserted by this cursor's AddNew+Update at the end of the keyset and return its ordinal.
    /// Three recorded dynaset AddNew traces reach Update with an incomplete store (<c>ObservedCount == 1</c>, no move
    /// since open or Requery) and still answer the post-full-table ordinal immediately on LastModified:
    /// <c>r-cursor-1/edit-addnew-generated</c> (call 6 open on 2-row G, call 31 AddNew, call 35 Update, call 41
    /// LastModified -&gt; 02020000, followed by MoveLast and a 3-row walk to EOF),
    /// <c>r-cursor-1b/lastmodified-addnew</c> (call 36 open on 8-row F, call 41 AddNew, call 46 Update, calls 47/51
    /// LastModified -&gt; 08020000), and <c>r-cursor-1b/lastmodified-clone-family</c> (call 28 rp.Requery resets 8-row F
    /// to 1 populated row, call 31 AddNew, call 34 Update, calls 35/39/42 LastModified -&gt; 08020000). The three SQL
    /// dynasets in <c>r-def-cursor-dao/addnew-landing-by-index-and-type</c> (calls 113/143/173 -&gt; 08020000) call
    /// MoveFirst+Move(2) before AddNew and take the already-complete <see cref="OccurrenceStore{T}.AppendIfComplete"/>
    /// path. When completing an incomplete store after Update has already published <paramref name="row"/> to the table
    /// pages, <c>ProduceAll</c> may scan <paramref name="row"/>; keep it once at the end of the keyset rather than
    /// duplicating it. Confirmed on 2,048-row (&gt;500-row) unpopulated dynasets in
    /// <c>r-q24-bookmarks/q5-dyn-big-addnew-unmoved</c> (calls 17-37: Big with PK, RecordCount 1 -&gt; 2049, LastModified
    /// ec0a0000, MoveLast -&gt; ordinal 2048 / ID 9001), <c>r-q24-bookmarks/q5-dyn-big-addnew-unmoved-nopk</c> (calls 17-37: BigNoPk),
    /// <c>r-q24-bookmarks/r2-q5-dyn-big-addnew-jump-lm</c> (calls 12-17: Bookmark = LastModified lands at ordinal 2048),
    /// <c>r-q24-bookmarks/r2-q5-dyn-big-addnew-low-pk</c> (calls 12-21: low PK 0 still appends at ordinal 2048 / ec0a0000), and inside
    /// transactions in <c>r-q24-bookmarks/q5-dyn-big-addnew-unmoved-begintrans</c> / <c>r-q24-bookmarks/q5-dyn-big-addnew-begintrans-after-open</c>
    /// (Rollback keyset reversion in <c>r-q24-bookmarks/r2-q5-dyn-big-begintrans-rollback-detail</c> is handled at the transaction/DAO layer).
    /// </summary>
    public int? OnRowInserted(RowId row)
    {
        if (!_family.Store.Complete)
        {
            int before = _family.Store.ObservedCount;
            _family.Store.ProduceAll();
            int count = _family.Store.ObservedCount;
            for (int i = before; i < count; i++)
            {
                if (_family.Store[i] == row)
                {
                    if (i == count - 1)
                    {
                        _family.MarkAddNewInCurrentLevel();
                        return i;
                    }
                    _family.Store.RemoveAt(i);
                    break;
                }
            }
        }
        int? appended = _family.Store.AppendIfComplete(row);
        if (appended is not null)
        {
            _family.MarkAddNewInCurrentLevel();
            if (_family.AppendOnly && _position.Tag == PositionTag.Empty)
            {
                _position.MarkAfterAppend();
            }
        }
        return appended;
    }

    /// <summary>The keyset bookmark for an already-populated ordinal, preserving monotonic keyset slots across deletes (r-q53-conv-abspos-subq-loc/abspos-delete-edit-accdb, abspos-delete-edit-mdb calls 138, 219).</summary>
    public byte[]? BookmarkForOrdinal(int ordinal) =>
        _family.BookmarkBase is uint @base && ordinal >= 0 && ordinal < _family.Store.ObservedCount
            ? KeysetBookmark.Encode(@base, _family.Store.KeysetSlotAt(ordinal))
            : null;

    /// <summary>
    /// AbsolutePosition assignment on a dynaset or snapshot (r-q53-conv-abspos-subq-loc/abspos-get-put-read-accdb,
    /// abspos-get-put-read-mdb, abspos-delete-edit-accdb, abspos-delete-edit-mdb): operates over the populated frontier without populating forward.
    /// Negative targets fail OutOfRange (3001) even on an empty recordset; on an empty recordset 0 fails NoCurrentRecord
    /// (3021); targets &gt; ObservedCount fail OutOfRange (3001); target == ObservedCount clamps to ObservedCount - 1.
    /// Valid targets reposition from At, BOF, EOF, Deleted, DeletedBySibling and BookmarkInvalid.
    /// </summary>
    public CursorFailure? SetAbsolutePosition(int target)
    {
        if (_family.UnrecordedRollback is not null || _family.PureNavigationRollback)
        {
            return CursorFailure.NotObserved;
        }
        if (target < 0)
        {
            return CursorFailure.OutOfRange;
        }
        long count = _family.Store.ObservedCount;
        if (count == 0)
        {
            return target == 0 ? CursorFailure.NoCurrentRecord : CursorFailure.OutOfRange;
        }
        if (target > count)
        {
            return CursorFailure.OutOfRange;
        }
        int clamped = (int)Math.Min(target, count - 1);
        _bookmarkInvalidAnchorDeleted = false;
        _findRetainedBof = false;
        _findRetainedEof = false;
        _row.Unbind();
        return _position.Seek(clamped) ? null : CursorFailure.OutOfRange;
    }

    /// <summary>
    /// PercentPosition on a dynaset or snapshot (R-CURSOR-1 CUR-POP, qualified): 100 * ordinal / the populated count, so a
    /// partly populated recordset reads on its frontier (r-cursor-1b/percent-partial-population: 0.1996008 at the first
    /// row of 501). No current row: NoCurrentRecord (3021 at EOF and on an empty recordset, r-dao-1b/recordset-members-at-eof,
    /// r-cursor-1b/position-assign-empty-single).
    /// </summary>
    public float? PercentPosition(out CursorFailure? failure)
    {
        if (_family.UnrecordedRollback is not null || _family.PureNavigationRollback)
        {
            failure = CursorFailure.NotObserved;
            return null;
        }
        failure = _position.Current is null ? CursorFailure.NoCurrentRecord : null;
        return _position.Current is int ordinal ? (float)(100.0 * ordinal / _family.Store.ObservedCount) : null;
    }

    /// <summary>
    /// PercentPosition assignment on a dynaset or snapshot (qualified): the ordinal trunc(percent * count / 100) over the
    /// populated count, which assignment never extends; the count itself gives the last populated row and anything outside
    /// 0..count refuses (3001; r-cursor-1b/percent-assign, percent-assign-bounds: 199 accepted and 200 refused at count 1).
    /// No current row: NoCurrentRecord, observed on an empty recordset (position-assign-empty-single); BOF and EOF of a
    /// non-empty one are taken to answer the same and are not observed.
    /// </summary>
    public CursorFailure? SetPercentPosition(float percent)
    {
        if (_family.UnrecordedRollback is not null || _family.PureNavigationRollback)
        {
            return CursorFailure.NotObserved;
        }
        if (_position.Current is null)
        {
            return CursorFailure.NoCurrentRecord;
        }
        if (!float.IsFinite(percent))
        {
            return CursorFailure.OutOfRange;
        }
        long count = _family.Store.ObservedCount;
        double target = Math.Truncate(percent * (double)count / 100.0);
        if (target < 0 || target > count)
        {
            return CursorFailure.OutOfRange;
        }
        _bookmarkInvalidAnchorDeleted = false;
        _findRetainedBof = false;
        _findRetainedEof = false;
        _row.Unbind();
        return _position.Seek((int)Math.Min((long)target, count - 1)) ? null : CursorFailure.OutOfRange;
    }

    public MoveOutcome MoveFirst()
    {
        if (_family.UnrecordedRollback is not null)
        {
            return MoveOutcome.NotModelled;
        }
        _findRetainedBof = false;
        _findRetainedEof = false;
        return Moved(_position.MoveFirst());
    }

    public MoveOutcome MoveLast()
    {
        if (_family.UnrecordedRollback is not null || _family.PureNavigationRollback)
        {
            return MoveOutcome.NotModelled;
        }
        _findRetainedBof = false;
        _findRetainedEof = false;
        return Moved(_position.MoveLast());
    }

    public MoveOutcome MoveNext()
    {
        if (_family.UnrecordedRollback is not null || _family.PureNavigationRollback)
        {
            return MoveOutcome.NotModelled;
        }
        bool hadRetainedBof = _findRetainedBof;
        bool hadRetainedEof = _findRetainedEof;
        bool hadNoMatch = _position.NoMatch;
        MoveOutcome outcome = Moved(_position.MoveNext());
        if (outcome == MoveOutcome.Moved)
        {
            _findRetainedBof = false;
            _findRetainedEof = false;
        }
        else if (outcome == MoveOutcome.ReachedBoundary && (hadRetainedBof || hadRetainedEof))
        {
            // evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb, find-miss-recovery-mdb (calls 330, 910):
            // stepping past EOF from a FindLast miss started at BOF retains BOF=True alongside EOF=True and keeps NoMatch=True.
            _findRetainedBof = hadRetainedBof;
            _findRetainedEof = false;
            if (hadNoMatch)
            {
                _position.FindFailed();
            }
        }
        return outcome;
    }

    public MoveOutcome MovePrevious()
    {
        if (_family.UnrecordedRollback is not null || _family.PureNavigationRollback)
        {
            return MoveOutcome.NotModelled;
        }
        bool hadRetainedBof = _findRetainedBof;
        bool hadRetainedEof = _findRetainedEof;
        bool hadNoMatch = _position.NoMatch;
        MoveOutcome outcome = Moved(_position.MovePrevious());
        if (outcome == MoveOutcome.Moved)
        {
            _findRetainedBof = false;
            _findRetainedEof = false;
        }
        else if (outcome == MoveOutcome.ReachedBoundary && (hadRetainedBof || hadRetainedEof))
        {
            // evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb, find-miss-recovery-mdb (calls 403, 983):
            // stepping before BOF from a FindFirst miss started at EOF retains EOF=True alongside BOF=True and keeps NoMatch=True.
            _findRetainedEof = hadRetainedEof;
            _findRetainedBof = false;
            if (hadNoMatch)
            {
                _position.FindFailed();
            }
        }
        return outcome;
    }

    public MoveOutcome Move(long rows)
    {
        if (_family.UnrecordedRollback is not null || _family.PureNavigationRollback)
        {
            return MoveOutcome.NotModelled;
        }
        _findRetainedBof = false;
        _findRetainedEof = false;
        return Moved(_position.Move(rows));
    }

    private MoveOutcome Moved(MoveOutcome outcome)
    {
        if (outcome != MoveOutcome.NotModelled)
        {
            _bookmarkInvalidAnchorDeleted = false;
            _row.Unbind();
            _family.Snapshot?.Stamp(_family.Store, _row); // the move's population, at the serial it read
        }
        return outcome;
    }

    /// <summary>
    /// The current occurrence's keyset bookmark (<see cref="KeysetBookmark"/>), or NoCurrentRecord; NotObserved without a
    /// known base or after a cursor Delete shifted the store.
    /// </summary>
    public byte[]? GetBookmark(out CursorFailure? failure)
    {
        if (_family.UnrecordedRollback is not null)
        {
            failure = CursorFailure.NotObserved;
            return null;
        }
        if (_position.Current is not int ordinal)
        {
            failure = CursorFailure.NoCurrentRecord;
            return null;
        }
        if (_family.BookmarkBase is not uint @base)
        {
            failure = CursorFailure.NotObserved;
            return null;
        }
        failure = null;
        return KeysetBookmark.Encode(@base, _family.Store.KeysetSlotAt(ordinal));
    }

    /// <summary>
    /// Position on the occurrence a bookmark names (CUR-ID). Only populated occurrences are named: validity follows
    /// population, and an assignment populates nothing (q2/id-bookmark-requery-populated: after Requery with one row
    /// populated, the earlier bookmark of the third row is 3159; after MoveLast or Move 2 it is accepted). A rejected
    /// assignment clears the current record while keeping BOF/EOF false and preserving the prior ordinal for
    /// AbsolutePosition (r-cursor-1b/clone-bookmark-sharing, r-q-cursor-dao/id-bookmark-after-requery-and-reinsert,
    /// r-q2-cursor-dao/id-bookmark-requery-populated). An occurrence whose row another session deleted is still named, as
    /// on ACE (q/id-bookmark-assign-deleted-and-beyond); reading its fields then answers
    /// <see cref="CursorFailure.DeletedRecord"/> (DAO 3167). An empty array succeeds and moves nothing
    /// (c1/id-bookmark-shape, fix/id-bookmark-assign-fresh: the Bookmark read after it is unchanged).
    /// </summary>
    public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark)
    {
        if (_family.UnrecordedRollback is not null || _family.PureNavigationRollback)
        {
            return CursorFailure.NotObserved;
        }
        if (bookmark.IsEmpty)
        {
            return null;
        }
        if (_position.Tag == PositionTag.DeletedBySibling
            && bookmark.Length == 4
            && bookmark[0] == 0xFF && bookmark[1] == 0xFF && bookmark[2] == 0xFF && bookmark[3] == 0xFF)
        {
            // r-q53-conv-abspos-subq-loc/abspos-delete-edit-accdb, abspos-delete-edit-mdb calls 144-153:
            // assigning 0xFFFFFFFF after a sibling deleted the current row fails 3001 ("Invalid argument.")
            // and keeps BOF/EOF false and AbsolutePosition at the deleted anchor ordinal.
            return CursorFailure.OutOfRange;
        }
        if (_family.BookmarksInvalidatedByDelete || _family.SnapshotRequeried || _family.BookmarkBase is not uint @base)
        {
            return CursorFailure.NotObserved;
        }
        _bookmarkInvalidAnchorDeleted = false;
        _findRetainedBof = false;
        _findRetainedEof = false;
        if (KeysetBookmark.Decode(bookmark, @base) is not int ordinal || ordinal >= _family.Store.ObservedCount)
        {
            _row.Unbind();
            _position.MarkBookmarkInvalid();
            return CursorFailure.InvalidBookmark;
        }
        _row.Unbind();
        return _position.Seek(ordinal) ? null : CursorFailure.InvalidBookmark;
    }

    public FieldResult Read(ColumnDescriptor column)
    {
        if (_family.UnrecordedRollback is { } unrecorded)
        {
            return new FieldResult(default, CursorFailure.NotObserved, unrecorded);
        }
        if (_position.Tag == PositionTag.DeletedBySibling)
        {
            return new FieldResult(default, CursorFailure.DeletedRecord, "the current record was deleted");
        }
        if (_family.Snapshot is not { } snapshot || _position.Current is not int ordinal)
        {
            return _row.Read(CurrentRoot, column);
        }
        snapshot.Stamp(_family.Store, _row);
        return snapshot.Read(_row, ordinal, _family.Store[ordinal], column);
    }

    public TextFieldRead ReadText(ColumnDescriptor column)
    {
        if (_family.UnrecordedRollback is { } unrecorded)
        {
            return new TextFieldRead(new FieldResult(default, CursorFailure.NotObserved, unrecorded));
        }
        if (_position.Tag == PositionTag.DeletedBySibling)
        {
            return new TextFieldRead(new FieldResult(default, CursorFailure.DeletedRecord, "the current record was deleted"));
        }
        if (_family.Snapshot is not { } snapshot || _position.Current is not int ordinal)
        {
            return _row.ReadText(CurrentRoot, column);
        }
        snapshot.Stamp(_family.Store, _row);
        return snapshot.ReadText(_row, ordinal, _family.Store[ordinal], column);
    }

    /// <summary>
    /// Find (R-CURSOR-1 CUR-FIND, qualified.md): FindFirst tests from the first occurrence forward, FindLast from the last
    /// backward (populating the store), FindNext and FindPrevious from the occurrence after or before the current one; no
    /// wrap. A match becomes current and clears NoMatch. A miss sets NoMatch: FindFirst leaves the first row current,
    /// FindLast populates and leaves the last row current (retaining prior BOF/EOF), and FindNext/FindPrevious leave the
    /// row that was current (evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb, find-miss-recovery-mdb). At
    /// BOF or EOF FindNext and FindPrevious test nothing; an empty recordset sets NoMatch. A failing test is
    /// <see cref="CriteriaFailed"/>'s rule. A forward-only cursor does not Find (the adapter refuses it, 3219). A test
    /// past the first row populates the first move's chunk, as a snapshot's Find does on ACE (r-q12-snapshot-fix/
    /// find-tested-field: row 5 of 5 keeps its value). A snapshot tests its rows through its own reads; a tested value the
    /// records do not decide stops the Find where it was (<see cref="FindOpen.UndecidedSnapshotValue"/>).
    /// </summary>
    public FindResult Find(FindDirection direction, IRowPredicate predicate)
    {
        OccurrenceStore<RowId> store = _family.Store;
        int countBefore = store.ObservedCount;
        bool movedBefore = store.FirstMoveDone;
        try
        {
            return Search(direction, predicate);
        }
        finally
        {
            if (_family.Snapshot is { } snapshot)
            {
                snapshot.Stamp(store, _row); // a FindLast populates rows it may not test
                snapshot.FindEnded(store, countBefore, movedBefore);
            }
        }
    }

    private FindResult Search(FindDirection direction, IRowPredicate predicate)
    {
        if (_family.UnrecordedRollback is not null || _family.PureNavigationRollback)
        {
            return new FindResult(FindOutcome.NotModelled);
        }
        OccurrenceStore<RowId> store = _family.Store;
        PositionTag tag = _position.Tag;
        int? current = _position.Current;
        bool savedBof = Bof;
        bool savedEof = Eof;
        if (tag is PositionTag.CloneRequeried or PositionTag.RolledBackNoCurrent)
        {
            return new FindResult(FindOutcome.NotModelled);
        }
        bool effectivelyEmpty = tag == PositionTag.Empty && store.Next(null) is null;
        if (tag == PositionTag.Empty && !effectivelyEmpty && direction != FindDirection.First)
        {
            // Only FindFirst after AddNew/Update on an initially-empty dynaset is recorded
            // (evidence/r-expr-locale/invoke-1033 calls 120..143); FindLast/FindNext/FindPrevious stay named.
            return new FindResult(FindOutcome.NotModelled);
        }
        if (effectivelyEmpty || (direction is FindDirection.Next or FindDirection.Previous && tag is not (PositionTag.At or PositionTag.Deleted)))
        {
            _position.FindFailed();
            return new FindResult(FindOutcome.NotFound);
        }
        bool forward = direction is FindDirection.First or FindDirection.Next;
        int? start = direction switch
        {
            FindDirection.First => store.Next(null),
            FindDirection.Last => store.Previous(null),
            FindDirection.Next when tag == PositionTag.Deleted => _position.DeletedAnchor is int da ? store.NextAfterDeleted(da) : null,
            FindDirection.Next => store.Next(current),
            FindDirection.Previous when tag == PositionTag.Deleted => _position.DeletedAnchor is int da ? store.PreviousBeforeDeleted(da) : null,
            _ => store.Previous(current),
        };
        for (int? at = start; at is int ordinal; at = forward ? store.Next(ordinal) : store.Previous(ordinal))
        {
            _row.Unbind();
            if (_family.Snapshot is null && _row.IsDeleted(store[ordinal]))
            {
                // evidence/r-q119-dao-find-seek-recovery/find-sql-and-deleted-accdb, find-sql-and-deleted-mdb:
                // skip externally deleted rows cleanly without evaluating row expressions or raising 3167.
                continue;
            }
            _position.Seek(ordinal);
            if (_family.Snapshot is { } snapshot)
            {
                snapshot.UndecidedRead = false;
            }
            RowTest test = predicate.Test(this);
            if (_family.Snapshot is { UndecidedRead: true })
            {
                _row.Unbind();
                _position.Return(tag, current);
                return new FindResult(FindOutcome.NotModelled, FindOpen.UndecidedSnapshotValue);
            }
            switch (test)
            {
                case RowTest.Match:
                    _findRetainedBof = false;
                    _findRetainedEof = false;
                    _position.FindFound(ordinal);
                    return new FindResult(FindOutcome.Found);
                case RowTest.Failed:
                    _row.Unbind();
                    _position.Return(tag, current);
                    _findRetainedBof = savedBof && !_position.Bof;
                    _findRetainedEof = savedEof && !_position.Eof;
                    return CriteriaFailed(direction);
            }
        }
        _row.Unbind();
        switch (direction)
        {
            case FindDirection.First:
                // evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb, find-miss-recovery-mdb:
                // FindFirst miss lands on AbsPos=0 (first row) while retaining prior BOF/EOF flags.
                if (store.Next(null) is int first)
                {
                    _position.Seek(first);
                    _findRetainedBof = savedBof;
                    _findRetainedEof = savedEof;
                }
                else
                {
                    _position.Return(tag, current);
                }
                break;
            case FindDirection.Last:
                // evidence/r-q119-dao-find-seek-recovery/find-miss-recovery-accdb, find-miss-recovery-mdb:
                // FindLast miss populates to full count and lands on AbsPos=count-1 while retaining prior BOF/EOF flags.
                if (store.Previous(null) is int last)
                {
                    _position.Seek(last);
                    _findRetainedBof = savedBof;
                    _findRetainedEof = savedEof;
                }
                else
                {
                    _position.Return(tag, current);
                }
                break;
            default:
                _position.Return(tag, current);
                break;
        }
        _position.FindFailed();
        return new FindResult(FindOutcome.NotFound);
    }

    /// <summary>
    /// A Find whose criteria failed, before the search or on a row (CUR-FIND;
    /// evidence/r-q119-dao-find-seek-recovery/find-error-state-accdb, find-error-state-mdb,
    /// find-empty-args-seek-accdb, find-empty-args-seek-mdb):
    /// On an empty cursor, FindFirst/FindLast short-circuit to NoMatch=True (NotFound) and FindNext/FindPrevious
    /// report parse/bind errors while leaving NoMatch unchanged (or NoMatch=True when <paramref name="isAdmitOnly"/>).
    /// On a non-empty cursor, an admission-only non-boolean criteria (<paramref name="isAdmitOnly"/>) with 0 candidate
    /// rows returns NotFound; otherwise NoMatch is preserved, FindFirst positions on AbsPos=0, FindLast populates and
    /// positions on AbsPos=count-1 (both retaining prior BOF/EOF flags), and FindNext/FindPrevious keep position.
    /// </summary>
    public FindResult CriteriaFailed(FindDirection direction, bool isAdmitOnly = false)
    {
        OccurrenceStore<RowId> store = _family.Store;
        PositionTag tag = _position.Tag;
        bool savedBof = Bof;
        bool savedEof = Eof;
        bool effectivelyEmpty = tag == PositionTag.Empty && store.Next(null) is null;
        if (tag == PositionTag.Empty && !effectivelyEmpty && direction != FindDirection.First)
        {
            return new FindResult(FindOutcome.NotModelled);
        }
        if (effectivelyEmpty)
        {
            if (direction is FindDirection.First or FindDirection.Last || isAdmitOnly)
            {
                _position.FindFailed();
                return new FindResult(FindOutcome.NotFound);
            }
            return new FindResult(FindOutcome.Failed);
        }
        if (isAdmitOnly && !HasFindCandidates(direction))
        {
            _position.FindFailed();
            return new FindResult(FindOutcome.NotFound);
        }
        if (direction == FindDirection.First)
        {
            _row.Unbind();
            if (store.Next(null) is int first)
            {
                _position.Seek(first);
                _findRetainedBof = savedBof;
                _findRetainedEof = savedEof;
            }
            return new FindResult(FindOutcome.Failed);
        }
        if (direction == FindDirection.Last)
        {
            _row.Unbind();
            if (store.Previous(null) is int last)
            {
                _position.Seek(last);
                _findRetainedBof = savedBof;
                _findRetainedEof = savedEof;
            }
            _family.Snapshot?.Stamp(store, _row);
            return new FindResult(FindOutcome.Failed);
        }
        return new FindResult(FindOutcome.Failed);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _row.Dispose();
        _family.Detach(this);
    }
}