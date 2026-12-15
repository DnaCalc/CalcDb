using CalcDb.Isam.Browser;
using CalcDb.Values.Portable;

namespace CalcDb.Isam.Portable;

/// <summary>
/// One DAO <c>Error</c> record stored inside the live <c>DBEngine.Errors</c> collection (<c>T-INT-46</c>,
/// <c>II-13 §13</c>, <c>R-ERR-1</c>). Kept separate from the per-<see cref="CalcDb.Foundation.CallDomainId"/>
/// <see cref="PortableErrorSlot"/> (<c>IErrorInfo</c>) and <see cref="PortableExcepInfo"/> (<c>EXCEPINFO</c>).
/// </summary>
public sealed record PortableDaoErrorEntry(
    int Number,
    string Source,
    string Description,
    string HelpFile,
    int HelpContext,
    int HResult);

/// <summary>
/// Live <c>DBEngine.Errors</c> collection state plus ACE-matching DAO error factory helpers
/// (<c>W-08/portable-caller</c>, <c>FND-ERROR</c>, <c>T-INT-46</c>, <c>R-ERR-1</c>).
/// </summary>
public sealed class PortableDaoErrorBridge
{
    public const string HelpFile = "jeterr40.chm";

    // Exact ACE DAO error descriptions from retained oracle records (mirrored from DaoObject.cs).
    public const string InvalidArgument = "Invalid argument.";                                      // 3001 (R-ERR-1 ERR-EXCEP)
    public const string NoCurrentIndex = "Operation invalid without a current index.";              // 3019 (r-cursor-1/seek-arguments)
    public const string UpdateWithoutAddNewOrEdit = "Update or CancelUpdate without AddNew or Edit."; // 3020 (r-cursor-1b/option-readonly-write)
    public const string NoCurrentRecord = "No current record.";                                     // 3021 (r-str-ado-act/str-after-eof-close)
    public const string ReadOnlyObject = "Cannot update. Database or object is read-only.";         // 3027 (r-cursor-1b/option-readonly-write)
    public const string NullToNonVariant = "You tried to assign the Null value to a variable that is not a Variant data type."; // 3162 (r-sort-3b/mix-seek-b)
    public const string InvalidBookmark = "Not a valid bookmark.";                                  // 3159 (r-cursor-1b/move-start-bookmark)
    public const string InvalidOperation = "Invalid operation.";                                    // 3219 (r-cursor-1/pos-moves-forwardonly, TableDef Field.Value)
    public const string CouldNotBuildKey = "Could not build key.";                                  // 3250 (r-cursor-1/seek-arguments)
    public const string NotSupportedForType = "Operation is not supported for this type of object."; // 3251 (r-cursor-1/seek-arguments)
    public const string InvalidFieldType = "Invalid field data type.";                              // 3259 (r-dao-1-err-1/draft-tabledef-field)
    public const string ItemNotFound = "Item not found in this collection.";                        // 3265 (R-DAO-1 DAO-COLL)
    public const string RecordsetFieldOnly = "Property can be set only when the Field is part of a Recordset object's Fields collection."; // 3267 (r-dao-1b/field-properties-enumerated)
    public const string ObjectInvalid = "Object invalid or no longer set.";                         // 3420 (R-ACT-1 ACT-RETAIN)
    public const string ConversionError = "Data type conversion error.";                            // 3421 (r-cursor-1/seek-arguments)

    public static string NoReadDefinitions(string name) =>
        $"Could not read definitions; no read definitions permission for table or query '{name}'."; // 3110 (r-cat-1b/tabledef-members-ddl)

    public static string NoReadPermission(string name) =>
        $"Record(s) cannot be read; no read permission on '{name}'."; // 3112 (r-cat-1/catalog-accdb)

    public static string ObjectNotFound(string name) =>
        $"The Microsoft Access database engine could not find the object '{name}'. Make sure the object exists and that you spell its name and the path name correctly. If '{name}' is not a local object, check your network connection or contact the server administrator."; // 3011 (r-oracle-1/failed-call-t1)

    public static string NoInputTable(string name) =>
        $"The Microsoft Access database engine cannot find the input table or query '{name}'. Make sure it exists and that its name is spelled correctly."; // 3078 (r-dao-1-err-1/err-bind-types call 35)

    public static string FileNotFound(string path) =>
        $"Could not find file '{path}'."; // 3024 (r-err-1b/missing-file)

    public static string NotAnIndex(string name) =>
        $"'{name}' is not an index in this table."; // 3800 (r-cursor-1/id-index-switch)

    private readonly Lock _gate = new();
    private readonly List<PortableDaoErrorEntry> _entries = [];
    private long _version;

    public long Version
    {
        get
        {
            lock (_gate)
            {
                return _version;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public IReadOnlyList<PortableDaoErrorEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _entries];
        }
    }

    /// <summary>Explicitly clears the live <c>DBEngine.Errors</c> collection (for test/reset use only; never called on succeeding DAO operations per <c>R-ORACLE-1 OR-OBS</c>).</summary>
    public void Clear()
    {
        lock (_gate)
        {
            if (_entries.Count > 0)
            {
                _entries.Clear();
                _version++;
            }
        }
    }

    /// <summary>Replaces the live <c>DBEngine.Errors</c> collection with one DAO failure entry.</summary>
    public PortableDaoErrorEntry RecordDaoError(int number, string source, string description)
    {
        int hr = DaoHResult(number);
        string helpFile = number < 3000 ? string.Empty : HelpFile;
        int helpContext = number < 3000 ? -1 : 5000000 + number;
        PortableDaoErrorEntry entry = new(number, source, description, helpFile, helpContext, hr);
        lock (_gate)
        {
            _entries.Clear();
            _entries.Add(entry);
            _version++;
        }
        return entry;
    }

    /// <summary>Records a <see cref="PortableServiceFailure"/> in <c>DBEngine.Errors</c> only if it carries a DAO HRESULT (<c>0x800Axxxx</c>; <c>R-ORACLE-1 OR-OBS</c>).</summary>
    public void RecordFailure(PortableServiceFailure failure, string defaultSource)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (ExtractDaoErrorNumber(failure.HResult) is not int daoNumber)
        {
            return;
        }
        string source = failure.Source ?? defaultSource;
        RecordDaoError(daoNumber, source, failure.Message);
    }

    /// <summary>Computes the exact ACE DAO HRESULT (<c>0x800A0000 | number</c>, <c>Outcome.cs</c>).</summary>
    public static int DaoHResult(int daoErrorNumber) => unchecked((int)0x800A0000) | (daoErrorNumber & 0xFFFF);

    /// <summary>Extracts the DAO error number when <paramref name="hresult"/> uses facility <c>0x800A</c>.</summary>
    public static int? ExtractDaoErrorNumber(int hresult) =>
        (unchecked((uint)hresult) & 0xFFFF_0000u) == 0x800A_0000u
            ? hresult & 0xFFFF
            : null;

    /// <summary>Builds a <see cref="PortableServiceFailure"/> carrying exact ACE DAO HRESULT, Source, HelpFile, and HelpContext.</summary>
    public static PortableServiceFailure MakeDaoFailure(int number, string source, string description)
    {
        int hr = DaoHResult(number);
        string? helpFile = number < 3000 ? null : HelpFile;
        uint helpContext = number < 3000 ? 0u : (uint)(5000000 + number);
        return new PortableServiceFailure(
            hr,
            $"Dao.{number}",
            description,
            Source: source,
            HelpFile: helpFile,
            HelpContext: helpContext);
    }

    /// <summary>Builds a named <c>NotModelled.*</c> or <c>NotImplemented.*</c> refusal with <c>E_NOTIMPL</c>.</summary>
    public static PortableServiceFailure MakeRefusal(string refusalCode, string detail, string source = "CalcDb.Portable") =>
        new(
            PortableHResults.E_NOTIMPL,
            refusalCode,
            $"{refusalCode}: {detail}",
            Source: source);

    /// <summary>Translates a <see cref="BrowserReaderFailure"/> into an honest <see cref="PortableServiceFailure"/>.</summary>
    public static PortableServiceFailure FromBrowserReaderFailure(BrowserReaderFailure failure, string source)
    {
        ArgumentNullException.ThrowIfNull(failure);

        if (failure.Kind == BrowserReaderFailureKind.MemoryBudgetExhausted)
        {
            return new PortableServiceFailure(
                PortableHResults.E_OUTOFMEMORY,
                failure.Code,
                failure.Detail,
                Source: source);
        }

        if (failure.Kind == BrowserReaderFailureKind.NotModelled)
        {
            return MakeRefusal(failure.Code, failure.Detail, source);
        }

        if (failure.Kind == BrowserReaderFailureKind.SessionClosed)
        {
            return MakeDaoFailure(3420, source, ObjectInvalid);
        }

        if (failure.Kind == BrowserReaderFailureKind.TableNotFound)
        {
            return MakeDaoFailure(3011, source, failure.Detail);
        }

        if (failure.IndexRefusal is { } idxRefusal)
        {
            return idxRefusal switch
            {
                IndexRefusal.UnknownIndex => MakeDaoFailure(3800, source, failure.Detail),
                IndexRefusal.NoCurrentIndex => MakeDaoFailure(3019, source, NoCurrentIndex),
                IndexRefusal.TooManyKeys => MakeDaoFailure(3250, source, CouldNotBuildKey),
                IndexRefusal.SortOrderNotModelled => MakeRefusal("NotModelled.SortOrder", failure.Detail, source),
                IndexRefusal.KeyNotEncodable => MakeRefusal("NotModelled.SeekKeyCodec", failure.Detail, source),
                _ => new PortableServiceFailure(PortableHResults.E_FAIL, failure.Code, failure.Detail, Source: source),
            };
        }

        if (failure.CursorFailure is { } curFailure)
        {
            return curFailure switch
            {
                CursorFailure.NoCurrentRecord => MakeDaoFailure(3021, source, NoCurrentRecord),
                CursorFailure.InvalidBookmark => MakeDaoFailure(3159, source, InvalidBookmark),
                CursorFailure.UnknownField => MakeDaoFailure(3265, source, ItemNotFound),
                CursorFailure.OutOfRange => MakeDaoFailure(3001, source, InvalidArgument),
                CursorFailure.DeletedRecord => MakeDaoFailure(3167, source, "Record is deleted."),
                CursorFailure.NotObserved => MakeRefusal("NotObserved.CursorFailure", failure.Detail, source),
                _ => new PortableServiceFailure(PortableHResults.E_FAIL, failure.Code, failure.Detail, Source: source),
            };
        }

        return new PortableServiceFailure(
            PortableHResults.E_FAIL,
            failure.Code,
            failure.Detail,
            Source: source);
    }
}
