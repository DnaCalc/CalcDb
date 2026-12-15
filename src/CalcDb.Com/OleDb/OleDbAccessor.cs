using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Com.OleDb;

/// <summary>Rowset column descriptor mapped from <see cref="ColumnDescriptor"/> to OLE DB <see cref="DbColumnInfo"/>.</summary>
internal sealed record OleDbColumnSchema(
    ulong Ordinal,
    string Name,
    ushort DbType,
    ulong ColumnSize,
    byte Precision,
    byte Scale,
    uint Flags,
    ColumnDescriptor? SourceColumn)
{
    public bool IsBookmark => Ordinal == 0;

    public static OleDbColumnSchema[] Build(TableDefinition table, bool includeBookmark)
    {
        int offset = includeBookmark ? 1 : 0;
        var result = new OleDbColumnSchema[table.Columns.Count + offset];
        if (includeBookmark)
        {
            result[0] = new OleDbColumnSchema(
                Ordinal: 0,
                Name: string.Empty,
                DbType: OleDbConstants.DBTYPE_BYTES,
                ColumnSize: 8,
                Precision: 0,
                Scale: 0,
                Flags: OleDbConstants.DBCOLUMNFLAGS_ISBOOKMARK | OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH,
                SourceColumn: null);
        }

        for (int i = 0; i < table.Columns.Count; i++)
        {
            ColumnDescriptor col = table.Columns[i];
            byte effectiveType = col.CalculatedResultType ?? col.TypeCode;
            (ushort dbType, ulong colSize, byte prec, byte scale, uint flags) = MapColumnType(col, effectiveType);
            result[i + offset] = new OleDbColumnSchema(
                Ordinal: (ulong)(i + 1),
                Name: col.Name,
                DbType: dbType,
                ColumnSize: colSize,
                Precision: prec,
                Scale: scale,
                Flags: flags,
                SourceColumn: col);
        }

        return result;
    }

    private static (ushort DbType, ulong Size, byte Precision, byte Scale, uint Flags) MapColumnType(ColumnDescriptor col, byte typeCode)
    {
        uint nullable = OleDbConstants.DBCOLUMNFLAGS_ISNULLABLE | OleDbConstants.DBCOLUMNFLAGS_MAYBENULL;
        uint fixedFlags = OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH | nullable;

        return typeCode switch
        {
            NativeTypes.Boolean => (OleDbConstants.DBTYPE_BOOL, 2, 0, 0, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            NativeTypes.Byte => (OleDbConstants.DBTYPE_UI1, 1, 3, 0, fixedFlags),
            NativeTypes.Integer => (OleDbConstants.DBTYPE_I2, 2, 5, 0, fixedFlags),
            NativeTypes.Long => (OleDbConstants.DBTYPE_I4, 4, 10, 0, fixedFlags | (col.IsAutoNumber ? OleDbConstants.DBCOLUMNFLAGS_ISROWID : 0u)),
            NativeTypes.BigInt => (OleDbConstants.DBTYPE_I8, 8, 19, 0, fixedFlags),
            NativeTypes.Single => (OleDbConstants.DBTYPE_R4, 4, 7, 0, fixedFlags),
            NativeTypes.Double => (OleDbConstants.DBTYPE_R8, 8, 15, 0, fixedFlags),
            NativeTypes.Currency => (OleDbConstants.DBTYPE_CY, 8, 19, 4, fixedFlags),
            NativeTypes.DateTime => (OleDbConstants.DBTYPE_DATE, 8, 0, 0, fixedFlags),
            NativeTypes.Guid => (OleDbConstants.DBTYPE_GUID, 16, 0, 0, fixedFlags),
            NativeTypes.Numeric => (OleDbConstants.DBTYPE_NUMERIC, 19, col.NumericPrecision, col.NumericScale, fixedFlags),
            NativeTypes.Text => (OleDbConstants.DBTYPE_WSTR, (ulong)Math.Max(col.Length / 2, 0), 0, 0, col.IsFixed ? fixedFlags : nullable),
            NativeTypes.Memo => (OleDbConstants.DBTYPE_WSTR, 536870910UL, 0, 0, OleDbConstants.DBCOLUMNFLAGS_ISLONG | nullable),
            NativeTypes.Binary => (OleDbConstants.DBTYPE_BYTES, (ulong)Math.Max(col.Length, 0), 0, 0, col.IsFixed ? fixedFlags : nullable),
            NativeTypes.Ole => (OleDbConstants.DBTYPE_BYTES, 1073741823UL, 0, 0, OleDbConstants.DBCOLUMNFLAGS_ISLONG | nullable),
            _ => (OleDbConstants.DBTYPE_BYTES, (ulong)Math.Max(col.Length, 0), 0, 0, nullable),
        };
    }
}

/// <summary>Owned deep copy of one validated <see cref="DbBinding"/> declaration (II-14 §28; <c>OLE-ACCESS</c>).</summary>
internal sealed record CompiledBinding(
    DbBinding RawDeclaration,
    DbObject? CopiedObject,
    OleDbColumnSchema Schema,
    ushort BaseTargetType,
    bool BindValue,
    bool BindLength,
    bool BindStatus);

/// <summary>Owned compiled accessor plan with refcount (II-14 §28; <c>OLE-ACCESS</c>).</summary>
internal sealed class CompiledAccessor
{
    public CompiledAccessor(nuint handle, uint flags, CompiledBinding[] bindings)
    {
        Handle = handle;
        Flags = flags;
        Bindings = bindings;
        RefCount = 1;
    }

    public nuint Handle { get; }
    public uint Flags { get; }
    public CompiledBinding[] Bindings { get; }
    public uint RefCount { get; set; }
}

/// <summary>
/// Rowset-scoped <c>IAccessor</c> table and guarded x64 bound-row buffer transfer engine
/// (W-L5/factory-rowset, <c>mzxs</c>; II-14 §28, Figure F-177; R-OLEDB-1 <c>OLE-ACCESS</c>, <c>OLE-BUFFER</c>;
/// <c>T-PLAT-53</c>, <c>T-INT-02..04</c>).
/// </summary>
internal sealed unsafe class OleDbAccessorManager
{
    private static long s_nextHandle;

    private readonly OleDbColumnSchema[] _columns;
    private readonly bool _hasBookmark;
    private readonly Dictionary<nuint, CompiledAccessor> _accessors = [];

    public OleDbAccessorManager(OleDbColumnSchema[] columns, bool hasBookmark)
    {
        _columns = columns;
        _hasBookmark = hasBookmark;
    }

    public int LiveAccessorCount => _accessors.Count;

    public void InvalidateAll() => _accessors.Clear();

    public bool TryGet(nuint handle, out CompiledAccessor? accessor) => _accessors.TryGetValue(handle, out accessor);

    public int CreateAccessor(
        uint accessorFlags,
        ulong bindingCount,
        DbBinding* bindings,
        ulong cbRowSize,
        nuint* accessorOut,
        uint* statusesOut)
    {
        // Per II-14 §28 & R-OLEDB-1: cbRowSize is used for parameter/criteria sets, NEVER invented as a GetData row bound.
        _ = cbRowSize;

        if (accessorOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *accessorOut = OleDbConstants.DB_NULL_HACCESSOR;

        if (bindingCount > 0 && bindings is null)
        {
            return HResults.E_INVALIDARG;
        }

        // Validate accessor flags: rowsets admit DBACCESSOR_ROWDATA (with optional DBACCESSOR_OPTIMIZED);
        // parameter accessors, PASSBYREF, invalid zero, or unknown flags are refused DB_E_BADACCESSORFLAGS.
        const uint AllowedFlags = OleDbConstants.DBACCESSOR_ROWDATA | OleDbConstants.DBACCESSOR_OPTIMIZED;
        if ((accessorFlags & OleDbConstants.DBACCESSOR_ROWDATA) == 0 || (accessorFlags & ~AllowedFlags) != 0)
        {
            return OleDbHResults.DB_E_BADACCESSORFLAGS;
        }

        if (bindingCount > int.MaxValue)
        {
            return HResults.E_INVALIDARG;
        }

        int count = (int)bindingCount;
        var compiled = new CompiledBinding[count];
        bool anyError = false;

        for (int i = 0; i < count; i++)
        {
            DbBinding b = bindings[i];
            uint status = ValidateAndCompileBinding(in b, out CompiledBinding? plan);
            if (statusesOut is not null)
            {
                statusesOut[i] = status;
            }
            if (status != OleDbConstants.DBBINDSTATUS_OK || plan is null)
            {
                anyError = true;
            }
            else
            {
                compiled[i] = plan;
            }
        }

        if (anyError)
        {
            return OleDbHResults.DB_E_ERRORSOCCURRED;
        }

        nuint handle = (nuint)(ulong)Interlocked.Increment(ref s_nextHandle);
        _accessors[handle] = new CompiledAccessor(handle, accessorFlags, compiled);
        *accessorOut = handle;
        return HResults.S_OK;
    }

    public int AddRefAccessor(nuint handle, uint* refCountOut)
    {
        if (refCountOut is not null)
        {
            *refCountOut = 0;
        }
        if (!_accessors.TryGetValue(handle, out CompiledAccessor? accessor))
        {
            return OleDbHResults.DB_E_BADACCESSORHANDLE;
        }
        accessor.RefCount = checked(accessor.RefCount + 1);
        if (refCountOut is not null)
        {
            *refCountOut = accessor.RefCount;
        }
        return HResults.S_OK;
    }

    public int ReleaseAccessor(nuint handle, uint* refCountOut)
    {
        if (refCountOut is not null)
        {
            *refCountOut = 0;
        }
        if (!_accessors.TryGetValue(handle, out CompiledAccessor? accessor))
        {
            return OleDbHResults.DB_E_BADACCESSORHANDLE;
        }
        uint remaining = accessor.RefCount - 1;
        accessor.RefCount = remaining;
        if (remaining == 0)
        {
            _accessors.Remove(handle);
        }
        if (refCountOut is not null)
        {
            *refCountOut = remaining;
        }
        return HResults.S_OK;
    }

    public int GetBindings(nuint handle, uint* flagsOut, ulong* countOut, DbBinding** bindingsOut)
    {
        if (flagsOut is null || countOut is null || bindingsOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *flagsOut = 0;
        *countOut = 0;
        *bindingsOut = null;

        if (!_accessors.TryGetValue(handle, out CompiledAccessor? accessor))
        {
            return OleDbHResults.DB_E_BADACCESSORHANDLE;
        }

        int count = accessor.Bindings.Length;
        DbBinding* result = count > 0 ? OleDbTaskMem.AllocZeroed<DbBinding>((nuint)count) : null;
        if (count > 0 && result is null)
        {
            return OleDbHResults.E_OUTOFMEMORY;
        }

        for (int i = 0; i < count; i++)
        {
            DbBinding copy = accessor.Bindings[i].RawDeclaration;
            copy.Object = null;
            copy.BindExt = null;
            if (accessor.Bindings[i].CopiedObject is { } obj)
            {
                DbObject* nativeObj = OleDbTaskMem.AllocZeroed<DbObject>(1);
                if (nativeObj is null)
                {
                    for (int j = 0; j < i; j++)
                    {
                        if (result[j].Object is not null)
                        {
                            OleDbTaskMem.CoTaskMemFree(result[j].Object);
                        }
                    }
                    OleDbTaskMem.CoTaskMemFree(result);
                    return OleDbHResults.E_OUTOFMEMORY;
                }
                *nativeObj = obj;
                copy.Object = nativeObj;
            }
            result[i] = copy;
        }

        *flagsOut = accessor.Flags;
        *countOut = (ulong)count;
        *bindingsOut = result;
        return HResults.S_OK;
    }

    private uint ValidateAndCompileBinding(in DbBinding b, out CompiledBinding? plan)
    {
        plan = null;

        // 1. Validate ordinal against rowset schema (bookmark ordinal 0 allowed iff DBPROP_BOOKMARKS enabled).
        OleDbColumnSchema? schema = FindColumn(b.Ordinal);
        if (schema is null)
        {
            return OleDbConstants.DBBINDSTATUS_BADORDINAL;
        }

        // 2. Validate dwPart (must be non-empty subset of VALUE | LENGTH | STATUS).
        const uint ValidParts = OleDbConstants.DBPART_VALUE | OleDbConstants.DBPART_LENGTH | OleDbConstants.DBPART_STATUS;
        if (b.Part == 0 || (b.Part & ~ValidParts) != 0)
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }
        bool bindValue = (b.Part & OleDbConstants.DBPART_VALUE) != 0;
        bool bindLength = (b.Part & OleDbConstants.DBPART_LENGTH) != 0;
        bool bindStatus = (b.Part & OleDbConstants.DBPART_STATUS) != 0;

        // 3. Validate eParamIO (row accessors must have DBPARAMIO_NOTPARAM).
        if (b.ParamIO != OleDbConstants.DBPARAMIO_NOTPARAM)
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }

        // 4. Validate dwMemOwner (CLIENTOWNED only; PROVIDEROWNED without BYREF is BADBINDINFO per OLE DB spec).
        if (b.MemOwner == OleDbConstants.DBMEMOWNER_PROVIDEROWNED)
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }
        if (b.MemOwner != OleDbConstants.DBMEMOWNER_CLIENTOWNED)
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }

        // 5. Reject unsupported type modifiers (BYREF / VECTOR / ARRAY / RESERVED) and storage streams (reserved for wqqp).
        if ((b.Type & (OleDbConstants.DBTYPE_BYREF | OleDbConstants.DBTYPE_VECTOR | OleDbConstants.DBTYPE_ARRAY | OleDbConstants.DBTYPE_RESERVED)) != 0)
        {
            return OleDbConstants.DBBINDSTATUS_UNSUPPORTEDCONVERSION;
        }

        ushort targetType = b.Type;
        if (targetType == OleDbConstants.DBTYPE_IUNKNOWN)
        {
            // Explicit seam for W-L5/commands-updates-consumers (wqqp) ISequentialStream storage bindings.
            return b.Object is not null
                ? OleDbConstants.DBBINDSTATUS_NOINTERFACE
                : OleDbConstants.DBBINDSTATUS_UNSUPPORTEDCONVERSION;
        }

        if (b.Object is not null)
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }

        if (!IsSupportedTargetType(targetType) || !IsConversionAllowed(schema, targetType))
        {
            return OleDbConstants.DBBINDSTATUS_UNSUPPORTEDCONVERSION;
        }

        // 6. Check representable x64 offset arithmetic and non-overlapping bound parts within this binding (T-PLAT-53).
        ulong valueSize = FixedTypeByteSize(targetType) is int fixedBytes ? (ulong)fixedBytes : b.MaxLen;
        if (bindStatus && b.ObStatus > ulong.MaxValue - 4)
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }
        if (bindLength && b.ObLength > ulong.MaxValue - 8)
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }
        if (bindValue && b.ObValue > ulong.MaxValue - valueSize)
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }
        if (bindStatus && bindLength && RangesOverlap(b.ObStatus, 4, b.ObLength, 8))
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }
        if (bindStatus && bindValue && valueSize > 0 && RangesOverlap(b.ObStatus, 4, b.ObValue, valueSize))
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }
        if (bindLength && bindValue && valueSize > 0 && RangesOverlap(b.ObLength, 8, b.ObValue, valueSize))
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }

        // Deep-copy declaration so caller's temporary DBBINDING array can be immediately freed or overwritten.
        DbBinding copied = b;
        DbObject? copiedObject = b.Object is not null ? *b.Object : null;
        copied.Object = null;
        copied.BindExt = null;

        plan = new CompiledBinding(copied, copiedObject, schema, targetType, bindValue, bindLength, bindStatus);
        return OleDbConstants.DBBINDSTATUS_OK;
    }

    private OleDbColumnSchema? FindColumn(ulong ordinal)
    {
        if (ordinal == 0)
        {
            return _hasBookmark && _columns.Length > 0 ? _columns[0] : null;
        }
        int idx = _hasBookmark ? (int)ordinal : (int)(ordinal - 1);
        return idx >= 0 && idx < _columns.Length && _columns[idx].Ordinal == ordinal ? _columns[idx] : null;
    }

    private static bool RangesOverlap(ulong aStart, ulong aLen, ulong bStart, ulong bLen)
    {
        if (aLen == 0 || bLen == 0)
        {
            return false;
        }
        ulong aEnd = aStart + aLen;
        ulong bEnd = bStart + bLen;
        return aStart < bEnd && bStart < aEnd;
    }

    private static bool IsSupportedTargetType(ushort dbType) => dbType is
        OleDbConstants.DBTYPE_BOOL
        or OleDbConstants.DBTYPE_I1
        or OleDbConstants.DBTYPE_UI1
        or OleDbConstants.DBTYPE_I2
        or OleDbConstants.DBTYPE_UI2
        or OleDbConstants.DBTYPE_I4
        or OleDbConstants.DBTYPE_UI4
        or OleDbConstants.DBTYPE_I8
        or OleDbConstants.DBTYPE_UI8
        or OleDbConstants.DBTYPE_R4
        or OleDbConstants.DBTYPE_R8
        or OleDbConstants.DBTYPE_CY
        or OleDbConstants.DBTYPE_DATE
        or OleDbConstants.DBTYPE_DBDATE
        or OleDbConstants.DBTYPE_DBTIME
        or OleDbConstants.DBTYPE_DBTIMESTAMP
        or OleDbConstants.DBTYPE_NUMERIC
        or OleDbConstants.DBTYPE_DECIMAL
        or OleDbConstants.DBTYPE_GUID
        or OleDbConstants.DBTYPE_WSTR
        or OleDbConstants.DBTYPE_STR
        or OleDbConstants.DBTYPE_BSTR
        or OleDbConstants.DBTYPE_BYTES
        or OleDbConstants.DBTYPE_VARIANT;

    private static bool IsConversionAllowed(OleDbColumnSchema schema, ushort targetType)
    {
        if (schema.IsBookmark)
        {
            return targetType is OleDbConstants.DBTYPE_BYTES or OleDbConstants.DBTYPE_UI8 or OleDbConstants.DBTYPE_I8 or OleDbConstants.DBTYPE_VARIANT;
        }
        if (targetType == OleDbConstants.DBTYPE_VARIANT || targetType == schema.DbType)
        {
            return true;
        }
        if (targetType is OleDbConstants.DBTYPE_WSTR or OleDbConstants.DBTYPE_STR or OleDbConstants.DBTYPE_BSTR)
        {
            return true;
        }
        // Binary columns cannot convert directly to numeric/date/guid scalars (only BYTES, string, VARIANT).
        if (schema.DbType == OleDbConstants.DBTYPE_BYTES)
        {
            return targetType == OleDbConstants.DBTYPE_BYTES;
        }
        // GUID columns only convert to GUID, BYTES, string, VARIANT.
        if (schema.DbType == OleDbConstants.DBTYPE_GUID)
        {
            return targetType is OleDbConstants.DBTYPE_GUID or OleDbConstants.DBTYPE_BYTES;
        }
        // Date columns convert to DATE, DBDATE, DBTIME, DBTIMESTAMP, R8, string, VARIANT.
        if (schema.DbType == OleDbConstants.DBTYPE_DATE)
        {
            return targetType is OleDbConstants.DBTYPE_DATE or OleDbConstants.DBTYPE_DBDATE or OleDbConstants.DBTYPE_DBTIME
                or OleDbConstants.DBTYPE_DBTIMESTAMP or OleDbConstants.DBTYPE_R8;
        }
        // Text/Memo columns allow runtime conversion to numbers/bool/date/guid (with CANTCONVERTVALUE on bad data).
        if (schema.DbType == OleDbConstants.DBTYPE_WSTR)
        {
            return targetType != OleDbConstants.DBTYPE_BYTES;
        }
        // Numeric/Boolean columns convert across numeric/bool types (checked for sign/overflow at GetData time).
        return targetType is OleDbConstants.DBTYPE_BOOL
            or OleDbConstants.DBTYPE_I1 or OleDbConstants.DBTYPE_UI1
            or OleDbConstants.DBTYPE_I2 or OleDbConstants.DBTYPE_UI2
            or OleDbConstants.DBTYPE_I4 or OleDbConstants.DBTYPE_UI4
            or OleDbConstants.DBTYPE_I8 or OleDbConstants.DBTYPE_UI8
            or OleDbConstants.DBTYPE_R4 or OleDbConstants.DBTYPE_R8
            or OleDbConstants.DBTYPE_CY or OleDbConstants.DBTYPE_NUMERIC or OleDbConstants.DBTYPE_DECIMAL;
    }

    internal static int? FixedTypeByteSize(ushort dbType) => dbType switch
    {
        OleDbConstants.DBTYPE_I1 or OleDbConstants.DBTYPE_UI1 => 1,
        OleDbConstants.DBTYPE_I2 or OleDbConstants.DBTYPE_UI2 or OleDbConstants.DBTYPE_BOOL => 2,
        OleDbConstants.DBTYPE_I4 or OleDbConstants.DBTYPE_UI4 or OleDbConstants.DBTYPE_R4 => 4,
        OleDbConstants.DBTYPE_I8 or OleDbConstants.DBTYPE_UI8 or OleDbConstants.DBTYPE_R8
            or OleDbConstants.DBTYPE_CY or OleDbConstants.DBTYPE_DATE or OleDbConstants.DBTYPE_BSTR => 8,
        OleDbConstants.DBTYPE_DBDATE or OleDbConstants.DBTYPE_DBTIME => 6,
        OleDbConstants.DBTYPE_DBTIMESTAMP or OleDbConstants.DBTYPE_GUID or OleDbConstants.DBTYPE_DECIMAL => 16,
        OleDbConstants.DBTYPE_NUMERIC => 19,
        OleDbConstants.DBTYPE_VARIANT => 24,
        _ => null,
    };

    /// <summary>
    /// Execute a compiled accessor plan against the real row positioned on <paramref name="cursor"/>, writing ONLY
    /// into the consumer's bound slices inside <paramref name="pData"/> (II-14 §28; <c>OLE-BUFFER</c>, <c>T-PLAT-53</c>).
    /// </summary>
    public static int ExecuteGetData(CompiledAccessor accessor, RowId rowId, TableCursor cursor, byte* pData)
    {
        if (accessor.Bindings.Length == 0)
        {
            return HResults.S_OK;
        }
        if (pData is null)
        {
            return HResults.E_INVALIDARG;
        }

        int succeeded = 0;
        int failed = 0;
        bool unboundTruncation = false;

        foreach (CompiledBinding binding in accessor.Bindings)
        {
            uint status;
            ulong length = 0;

            if (binding.Schema.IsBookmark)
            {
                status = WriteBookmarkBinding(binding, rowId, pData, out length);
            }
            else
            {
                FieldResult field = cursor.Read(binding.Schema.SourceColumn!);
                if (field.Failure is not null || field.Value.Kind == NativeKind.Failed)
                {
                    status = OleDbConstants.DBSTATUS_E_UNAVAILABLE;
                }
                else
                {
                    NativeValue fieldVal = field.Value;
                    status = WriteFieldBinding(binding, in fieldVal, pData, out length);
                }
            }

            if (status == OleDbConstants.DBSTATUS_S_ISNULL)
            {
                // II-14 §28: Null is carried by status; leave value and length cells untouched when status is bound.
                if (binding.BindStatus)
                {
                    Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObStatus, status);
                    succeeded++;
                }
                else if (binding.BaseTargetType == OleDbConstants.DBTYPE_VARIANT && binding.BindValue)
                {
                    NativeVariant nullVar = default;
                    nullVar.Vt = (ushort)VarType.Null;
                    Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, nullVar);
                    if (binding.BindLength)
                    {
                        Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObLength, 24UL);
                    }
                    succeeded++;
                }
                else
                {
                    // Consumer did not bind status on a non-VARIANT Null column: cannot report Null cleanly.
                    failed++;
                }
                continue;
            }

            bool isSuccess = status is OleDbConstants.DBSTATUS_S_OK or OleDbConstants.DBSTATUS_S_TRUNCATED;
            if (binding.BindStatus)
            {
                Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObStatus, status);
            }
            if (isSuccess && binding.BindLength)
            {
                Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObLength, length);
            }

            if (isSuccess)
            {
                succeeded++;
                if (status == OleDbConstants.DBSTATUS_S_TRUNCATED && !binding.BindStatus)
                {
                    unboundTruncation = true;
                }
            }
            else
            {
                failed++;
            }
        }

        if (failed == 0 && !unboundTruncation)
        {
            return HResults.S_OK;
        }
        return succeeded > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private static uint WriteBookmarkBinding(CompiledBinding binding, RowId rowId, byte* pData, out ulong length)
    {
        Span<byte> bookmarkBytes = stackalloc byte[8];
        OleDbBookmark.Encode(rowId, bookmarkBytes);

        if (binding.BaseTargetType == OleDbConstants.DBTYPE_BYTES)
        {
            return WriteBytes(binding, bookmarkBytes, pData, out length);
        }
        if (binding.BaseTargetType is OleDbConstants.DBTYPE_UI8 or OleDbConstants.DBTYPE_I8)
        {
            length = 8;
            if (binding.BindValue)
            {
                ulong packed = BinaryPrimitives.ReadUInt64LittleEndian(bookmarkBytes);
                Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, packed);
            }
            return OleDbConstants.DBSTATUS_S_OK;
        }
        if (binding.BaseTargetType == OleDbConstants.DBTYPE_VARIANT)
        {
            length = 24;
            if (binding.BindValue)
            {
                NativeVariant v = default;
                v.Vt = (ushort)VarType.I8;
                v.Int64 = BinaryPrimitives.ReadInt64LittleEndian(bookmarkBytes);
                Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, v);
            }
            return OleDbConstants.DBSTATUS_S_OK;
        }
        length = 0;
        return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
    }

    private static uint WriteFieldBinding(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        length = 0;
        if (value.Kind == NativeKind.Null)
        {
            return OleDbConstants.DBSTATUS_S_ISNULL;
        }
        if (value.Kind is NativeKind.ExtendedDateTime or NativeKind.CalculatedError)
        {
            return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }

        ushort target = binding.BaseTargetType;
        switch (target)
        {
            case OleDbConstants.DBTYPE_WSTR:
                if (!TryFormatAsString(in value, out string? wstr))
                {
                    return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                }
                return WriteWStr(binding, wstr!, pData, out length);

            case OleDbConstants.DBTYPE_STR:
                if (!TryFormatAsString(in value, out string? astr))
                {
                    return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                }
                return WriteAnsiStr(binding, astr!, pData, out length);

            case OleDbConstants.DBTYPE_BSTR:
                if (!TryFormatAsString(in value, out string? bstrText))
                {
                    return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                }
                length = (ulong)bstrText!.Length * 2;
                if (binding.BindValue)
                {
                    nint bstr = Bstrs.FromUnits(bstrText.Length, bstrText, static (dst, src) => src.AsSpan().CopyTo(dst));
                    Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, bstr);
                }
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_BYTES:
                if (TryGetRawBytes(in value, out byte[]? rawBytes))
                {
                    return WriteBytes(binding, rawBytes!, pData, out length);
                }
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;

            case OleDbConstants.DBTYPE_GUID:
                return WriteGuid(binding, in value, pData, out length);

            case OleDbConstants.DBTYPE_BOOL:
                return WriteBool(binding, in value, pData, out length);

            case OleDbConstants.DBTYPE_I1:
            case OleDbConstants.DBTYPE_UI1:
            case OleDbConstants.DBTYPE_I2:
            case OleDbConstants.DBTYPE_UI2:
            case OleDbConstants.DBTYPE_I4:
            case OleDbConstants.DBTYPE_UI4:
            case OleDbConstants.DBTYPE_I8:
            case OleDbConstants.DBTYPE_UI8:
                return WriteInteger(binding, target, in value, pData, out length);

            case OleDbConstants.DBTYPE_R4:
                return WriteSingle(binding, in value, pData, out length);

            case OleDbConstants.DBTYPE_R8:
                return WriteDouble(binding, in value, pData, out length);

            case OleDbConstants.DBTYPE_CY:
                return WriteCurrency(binding, in value, pData, out length);

            case OleDbConstants.DBTYPE_DATE:
            case OleDbConstants.DBTYPE_DBDATE:
            case OleDbConstants.DBTYPE_DBTIME:
            case OleDbConstants.DBTYPE_DBTIMESTAMP:
                return WriteDate(binding, target, in value, pData, out length);

            case OleDbConstants.DBTYPE_NUMERIC:
                return WriteDbNumeric(binding, in value, pData, out length);

            case OleDbConstants.DBTYPE_DECIMAL:
                return WriteOleDecimal(binding, in value, pData, out length);

            case OleDbConstants.DBTYPE_VARIANT:
                return WriteVariant(binding, in value, pData, out length);

            default:
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }
    }

    private static uint WriteWStr(CompiledBinding binding, string text, byte* pData, out ulong length)
    {
        // II-14 §28, Figure F-177: obLength is the untruncated UTF-16LE byte count WITHOUT the NUL terminator.
        ulong payloadBytes = (ulong)text.Length * 2;
        length = payloadBytes;
        ulong maxLen = binding.RawDeclaration.MaxLen;

        if (!binding.BindValue)
        {
            return OleDbConstants.DBSTATUS_S_OK;
        }

        ulong neededWithNull = payloadBytes + 2;
        byte* dst = pData + binding.RawDeclaration.ObValue;

        if (maxLen >= neededWithNull)
        {
            if (text.Length > 0)
            {
                ReadOnlySpan<byte> srcBytes = MemoryMarshal.AsBytes(text.AsSpan());
                srcBytes.CopyTo(new Span<byte>(dst, srcBytes.Length));
            }
            Unsafe.WriteUnaligned<ushort>(dst + payloadBytes, 0);
            return OleDbConstants.DBSTATUS_S_OK;
        }

        // Truncated: NEVER write past obValue + maxLen (T-PLAT-53 canary guarantee).
        if (maxLen >= 2)
        {
            int copyChars = (int)((maxLen / 2) - 1);
            if (copyChars > 0)
            {
                ReadOnlySpan<byte> srcBytes = MemoryMarshal.AsBytes(text.AsSpan(0, copyChars));
                srcBytes.CopyTo(new Span<byte>(dst, srcBytes.Length));
            }
            Unsafe.WriteUnaligned<ushort>(dst + (copyChars * 2), 0);
        }
        return OleDbConstants.DBSTATUS_S_TRUNCATED;
    }

    private enum ExtractStatus : byte
    {
        Ok,
        Overflow,
        CantConvert,
    }

    private static byte[] EncodeWindowsAcp(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }
        fixed (char* pSrc = text)
        {
            int needed = OleDbTaskMem.WideCharToMultiByte(0 /* CP_ACP */, 0, pSrc, text.Length, null, 0, null, null);
            if (needed <= 0)
            {
                return Encoding.Latin1.GetBytes(text);
            }
            byte[] encoded = new byte[needed];
            fixed (byte* pDst = encoded)
            {
                _ = OleDbTaskMem.WideCharToMultiByte(0 /* CP_ACP */, 0, pSrc, text.Length, pDst, needed, null, null);
            }
            return encoded;
        }
    }

    private static uint WriteAnsiStr(CompiledBinding binding, string text, byte* pData, out ulong length)
    {
        byte[] encoded = EncodeWindowsAcp(text);
        length = (ulong)encoded.Length;
        ulong maxLen = binding.RawDeclaration.MaxLen;

        if (!binding.BindValue)
        {
            return OleDbConstants.DBSTATUS_S_OK;
        }

        byte* dst = pData + binding.RawDeclaration.ObValue;
        if (maxLen >= (ulong)encoded.Length + 1)
        {
            encoded.AsSpan().CopyTo(new Span<byte>(dst, encoded.Length));
            dst[encoded.Length] = 0;
            return OleDbConstants.DBSTATUS_S_OK;
        }

        if (maxLen >= 1)
        {
            int copyLen = (int)Math.Min(maxLen - 1, (ulong)encoded.Length);
            encoded.AsSpan(0, copyLen).CopyTo(new Span<byte>(dst, copyLen));
            dst[copyLen] = 0;
        }
        return OleDbConstants.DBSTATUS_S_TRUNCATED;
    }

    private static uint WriteBytes(CompiledBinding binding, ReadOnlySpan<byte> raw, byte* pData, out ulong length)
    {
        length = (ulong)raw.Length;
        if (!binding.BindValue)
        {
            return OleDbConstants.DBSTATUS_S_OK;
        }

        ulong maxLen = binding.RawDeclaration.MaxLen;
        byte* dst = pData + binding.RawDeclaration.ObValue;
        if (maxLen >= (ulong)raw.Length)
        {
            if (raw.Length > 0)
            {
                raw.CopyTo(new Span<byte>(dst, raw.Length));
            }
            return OleDbConstants.DBSTATUS_S_OK;
        }

        int copyLen = (int)Math.Min(maxLen, (ulong)raw.Length);
        if (copyLen > 0)
        {
            raw[..copyLen].CopyTo(new Span<byte>(dst, copyLen));
        }
        return OleDbConstants.DBSTATUS_S_TRUNCATED;
    }

    private static uint WriteGuid(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        Guid guid;
        if (value.Kind == NativeKind.Guid && value.Bytes is { Length: 16 })
        {
            guid = new Guid(value.Bytes);
        }
        else if (value.Kind == NativeKind.Text && Guid.TryParse(value.Text, out Guid parsed))
        {
            guid = parsed;
        }
        else
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }
        length = 16;
        if (binding.BindValue)
        {
            Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, guid);
        }
        return OleDbConstants.DBSTATUS_S_OK;
    }

    private static uint WriteBool(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        bool result;
        switch (value.Kind)
        {
            case NativeKind.Boolean:
                result = value.Boolean;
                break;
            case NativeKind.Byte or NativeKind.Integer or NativeKind.Long or NativeKind.BigInt or NativeKind.Currency:
                result = value.Integer != 0;
                break;
            case NativeKind.Single:
                result = BitConverter.UInt32BitsToSingle((uint)value.Bits) != 0f;
                break;
            case NativeKind.Double:
                result = BitConverter.UInt64BitsToDouble(value.Bits) != 0d;
                break;
            case NativeKind.Decimal:
                result = value.Decimal.Magnitude != 0;
                break;
            case NativeKind.Text:
                if (bool.TryParse(value.Text, out bool b))
                {
                    result = b;
                }
                else if (long.TryParse(value.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n))
                {
                    result = n != 0;
                }
                else
                {
                    length = 0;
                    return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                }
                break;
            default:
                length = 0;
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }

        length = 2;
        if (binding.BindValue)
        {
            Unsafe.WriteUnaligned<short>(pData + binding.RawDeclaration.ObValue, result ? (short)-1 : (short)0);
        }
        return OleDbConstants.DBSTATUS_S_OK;
    }

    private static uint WriteInteger(CompiledBinding binding, ushort target, in NativeValue value, byte* pData, out ulong length)
    {
        length = 0;
        ExtractStatus extract = TryExtractSignedInt128(in value, out Int128 n);
        if (extract == ExtractStatus.Overflow)
        {
            return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
        }
        if (extract != ExtractStatus.Ok)
        {
            return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }

        switch (target)
        {
            case OleDbConstants.DBTYPE_I1:
                if (n < sbyte.MinValue || n > sbyte.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                length = 1;
                if (binding.BindValue) Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, (sbyte)n);
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_UI1:
                if (n < 0) return OleDbConstants.DBSTATUS_E_SIGNMISMATCH;
                if (n > byte.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                length = 1;
                if (binding.BindValue) Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, (byte)n);
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_I2:
                if (n < short.MinValue || n > short.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                length = 2;
                if (binding.BindValue) Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, (short)n);
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_UI2:
                if (n < 0) return OleDbConstants.DBSTATUS_E_SIGNMISMATCH;
                if (n > ushort.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                length = 2;
                if (binding.BindValue) Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, (ushort)n);
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_I4:
                if (n < int.MinValue || n > int.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                length = 4;
                if (binding.BindValue) Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, (int)n);
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_UI4:
                if (n < 0) return OleDbConstants.DBSTATUS_E_SIGNMISMATCH;
                if (n > uint.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                length = 4;
                if (binding.BindValue) Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, (uint)n);
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_I8:
                if (n < long.MinValue || n > long.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                length = 8;
                if (binding.BindValue) Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, (long)n);
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_UI8:
                if (n < 0) return OleDbConstants.DBSTATUS_E_SIGNMISMATCH;
                if (n > ulong.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                length = 8;
                if (binding.BindValue) Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, (ulong)n);
                return OleDbConstants.DBSTATUS_S_OK;

            default:
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }
    }

    private static uint WriteSingle(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        float f;
        if (value.Kind == NativeKind.Single)
        {
            f = BitConverter.UInt32BitsToSingle((uint)value.Bits);
        }
        else if (TryExtractDouble(in value, out double d))
        {
            if (double.IsFinite(d) && (d < -float.MaxValue || d > float.MaxValue))
            {
                length = 0;
                return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
            }
            f = (float)d;
        }
        else
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }

        length = 4;
        if (binding.BindValue)
        {
            Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, f);
        }
        return OleDbConstants.DBSTATUS_S_OK;
    }

    private static uint WriteDouble(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        if (!TryExtractDouble(in value, out double d))
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }
        length = 8;
        if (binding.BindValue)
        {
            Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, d);
        }
        return OleDbConstants.DBSTATUS_S_OK;
    }

    private static uint WriteCurrency(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        long scaled;
        if (value.Kind == NativeKind.Currency)
        {
            scaled = value.Integer;
        }
        else
        {
            ExtractStatus extract = TryExtractDecimal(in value, out decimal dec);
            if (extract == ExtractStatus.Overflow)
            {
                length = 0;
                return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
            }
            if (extract != ExtractStatus.Ok)
            {
                length = 0;
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
            }
            try
            {
                scaled = decimal.ToOACurrency(dec);
            }
            catch (OverflowException)
            {
                length = 0;
                return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
            }
        }

        length = 8;
        if (binding.BindValue)
        {
            Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, scaled);
        }
        return OleDbConstants.DBSTATUS_S_OK;
    }

    private static uint WriteDate(CompiledBinding binding, ushort target, in NativeValue value, byte* pData, out ulong length)
    {
        double oaDate;
        if (value.Kind == NativeKind.DateTime)
        {
            oaDate = BitConverter.UInt64BitsToDouble(value.Bits);
        }
        else if (value.Kind == NativeKind.Double)
        {
            oaDate = BitConverter.UInt64BitsToDouble(value.Bits);
        }
        else if (value.Kind == NativeKind.Text && DateTime.TryParse(value.Text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed))
        {
            try
            {
                oaDate = parsed.ToOADate();
            }
            catch (OverflowException)
            {
                length = 0;
                return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
            }
        }
        else
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }

        if (target == OleDbConstants.DBTYPE_DATE)
        {
            length = 8;
            if (binding.BindValue)
            {
                Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, oaDate);
            }
            return OleDbConstants.DBSTATUS_S_OK;
        }

        if (!ScalarFormat.TryDateToUDate(oaDate, out OleUDate udate, out _))
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
        }

        if (target == OleDbConstants.DBTYPE_DBDATE)
        {
            length = 6;
            if (binding.BindValue)
            {
                var dbDate = new DbDate { Year = (short)udate.St.Year, Month = udate.St.Month, Day = udate.St.Day };
                Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, dbDate);
            }
            return OleDbConstants.DBSTATUS_S_OK;
        }
        if (target == OleDbConstants.DBTYPE_DBTIME)
        {
            length = 6;
            if (binding.BindValue)
            {
                var dbTime = new DbTime { Hour = udate.St.Hour, Minute = udate.St.Minute, Second = udate.St.Second };
                Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, dbTime);
            }
            return OleDbConstants.DBSTATUS_S_OK;
        }

        length = 16;
        if (binding.BindValue)
        {
            var ts = new DbTimeStamp
            {
                Year = (short)udate.St.Year,
                Month = udate.St.Month,
                Day = udate.St.Day,
                Hour = udate.St.Hour,
                Minute = udate.St.Minute,
                Second = udate.St.Second,
                Fraction = (uint)udate.St.Milliseconds * 1_000_000u,
            };
            Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, ts);
        }
        return OleDbConstants.DBSTATUS_S_OK;
    }

    private static uint WriteDbNumeric(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        NativeDecimal nd;
        byte prec = binding.RawDeclaration.Precision != 0 ? binding.RawDeclaration.Precision : binding.Schema.Precision;
        if (prec == 0)
        {
            prec = 38;
        }

        if (value.Kind == NativeKind.Decimal)
        {
            nd = value.Decimal;
        }
        else
        {
            ExtractStatus extract = TryExtractDecimal(in value, out decimal dec);
            if (extract == ExtractStatus.Overflow)
            {
                length = 0;
                return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
            }
            if (extract != ExtractStatus.Ok)
            {
                length = 0;
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
            }
            nd = FromClrDecimal(dec);
        }

        // Honor caller's requested bScale when caller explicitly specified bPrecision != 0, and enforce bPrecision digit bound.
        byte targetScale = binding.RawDeclaration.Precision != 0 ? binding.RawDeclaration.Scale : nd.Scale;
        if (targetScale > prec)
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
        }
        if (!TryRescaleNativeDecimal(nd, targetScale, prec, out NativeDecimal scaledNd))
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
        }

        length = 19;
        if (binding.BindValue)
        {
            DbNumeric num = default;
            num.Precision = prec;
            num.Scale = scaledNd.Scale;
            num.Sign = (scaledNd.Negative && scaledNd.Magnitude != 0) ? (byte)0 : (byte)1;
            Span<byte> valSpan = new Span<byte>(num.Val, 16);
            BinaryPrimitives.WriteUInt64LittleEndian(valSpan[..8], (ulong)scaledNd.Magnitude);
            BinaryPrimitives.WriteUInt64LittleEndian(valSpan[8..], (ulong)(scaledNd.Magnitude >> 64));
            Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, num);
        }
        return OleDbConstants.DBSTATUS_S_OK;
    }

    private static bool TryRescaleNativeDecimal(NativeDecimal source, byte targetScale, byte maxPrecision, out NativeDecimal result)
    {
        UInt128 mag = source.Magnitude;
        int delta = targetScale - source.Scale;
        if (delta > 0)
        {
            for (int i = 0; i < delta; i++)
            {
                if (mag > UInt128.MaxValue / 10)
                {
                    result = default;
                    return false;
                }
                mag *= 10;
            }
        }
        else if (delta < 0)
        {
            int drop = -delta;
            UInt128 divisor = 1;
            for (int i = 0; i < drop; i++)
            {
                if (divisor > UInt128.MaxValue / 10)
                {
                    // More than 38 digits dropped -> magnitude rounds to 0.
                    mag = 0;
                    divisor = 1;
                    break;
                }
                divisor *= 10;
            }
            if (divisor > 1)
            {
                UInt128 quotient = mag / divisor;
                UInt128 remainder = mag % divisor;
                UInt128 half = divisor / 2;
                if (remainder > half || (remainder == half && (quotient & 1) != 0))
                {
                    quotient++;
                }
                mag = quotient;
            }
        }

        if (maxPrecision < 38)
        {
            UInt128 limit = 1;
            for (int i = 0; i < maxPrecision; i++)
            {
                limit *= 10;
            }
            if (mag >= limit)
            {
                result = default;
                return false;
            }
        }

        result = new NativeDecimal(source.Negative && mag != 0, mag, targetScale);
        return true;
    }

    private static uint WriteOleDecimal(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        NativeDecimal nd;
        if (value.Kind == NativeKind.Decimal)
        {
            nd = value.Decimal;
        }
        else
        {
            ExtractStatus extract = TryExtractDecimal(in value, out decimal dec);
            if (extract == ExtractStatus.Overflow)
            {
                length = 0;
                return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
            }
            if (extract != ExtractStatus.Ok)
            {
                length = 0;
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
            }
            nd = FromClrDecimal(dec);
        }

        // OLE Automation DECIMAL holds 96-bit magnitude and scale 0..28.
        if (nd.Scale > TargetDeclarations.WindowsX64.Decimal.MaxScale || (nd.Magnitude >> 96) != 0)
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
        }

        length = 16;
        if (binding.BindValue)
        {
            var decVal = new DecimalValue(nd.Scale, nd.Negative && nd.Magnitude != 0, (uint)(nd.Magnitude >> 64), (ulong)nd.Magnitude);
            // Write the 16-byte tagDEC structure (wReserved=0, scale, sign, Hi32, Lo64).
            byte* dst = pData + binding.RawDeclaration.ObValue;
            Unsafe.WriteUnaligned<ushort>(dst, 0);
            dst[2] = decVal.Scale;
            dst[3] = decVal.Negative ? (byte)0x80 : (byte)0x00;
            Unsafe.WriteUnaligned<uint>(dst + 4, decVal.High32);
            Unsafe.WriteUnaligned<ulong>(dst + 8, decVal.Low64);
        }
        return OleDbConstants.DBSTATUS_S_OK;
    }

    private static uint WriteVariant(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        length = 24;
        if (!binding.BindValue)
        {
            return OleDbConstants.DBSTATUS_S_OK;
        }

        NativeVariant v = default;
        switch (value.Kind)
        {
            case NativeKind.Boolean:
                v = OleDbVariantHelper.FromBool(value.Boolean);
                break;
            case NativeKind.Byte:
                v.Vt = (ushort)VarType.UI1;
                *(byte*)&v.Int64 = (byte)value.Integer;
                break;
            case NativeKind.Integer:
                v = OleDbVariantHelper.FromI2((short)value.Integer);
                break;
            case NativeKind.Long:
                v = OleDbVariantHelper.FromI4((int)value.Integer);
                break;
            case NativeKind.BigInt:
                v.Vt = (ushort)VarType.I8;
                v.Int64 = value.Integer;
                break;
            case NativeKind.Single:
                v.Vt = (ushort)VarType.R4;
                *(uint*)&v.Int64 = (uint)value.Bits;
                break;
            case NativeKind.Double:
                v.Vt = (ushort)VarType.R8;
                v.Int64 = (long)value.Bits;
                break;
            case NativeKind.Currency:
                v.Vt = (ushort)VarType.Currency;
                v.Int64 = value.Integer;
                break;
            case NativeKind.DateTime:
                v.Vt = (ushort)VarType.Date;
                v.Int64 = (long)value.Bits;
                break;
            case NativeKind.Text:
                v = OleDbVariantHelper.FromBstr(value.Text ?? string.Empty);
                break;
            case NativeKind.Guid when value.Bytes is { Length: 16 }:
                v = OleDbVariantHelper.FromBstr(new Guid(value.Bytes).ToString("B").ToUpperInvariant());
                break;
            case NativeKind.Decimal:
                NativeDecimal nd = value.Decimal;
                if (nd.Scale > TargetDeclarations.WindowsX64.Decimal.MaxScale || (nd.Magnitude >> 96) != 0)
                {
                    length = 0;
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
                v = OwnedVariant.DecimalCell(new DecimalValue(nd.Scale, nd.Negative && nd.Magnitude != 0, (uint)(nd.Magnitude >> 64), (ulong)nd.Magnitude));
                break;
            case NativeKind.Binary or NativeKind.LongBinary when value.Bytes is { } raw:
            {
                nint psa = SafeArrays.Create(VarType.UI1, (0, raw.Length));
                try
                {
                    if (raw.Length > 0)
                    {
                        void* data = SafeArrays.ElementPointer(psa, 0);
                        raw.AsSpan().CopyTo(new Span<byte>(data, raw.Length));
                    }
                    v.Vt = (ushort)(VarType.Array | VarType.UI1);
                    v.Pointer = psa;
                }
                catch
                {
                    using OwnedVariant cleanup = OwnedVariant.TakeArray(psa, VarType.UI1);
                    throw;
                }
                break;
            }
            default:
                length = 0;
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }

        Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, v);
        return OleDbConstants.DBSTATUS_S_OK;
    }

    private static bool TryGetRawBytes(in NativeValue value, out byte[]? bytes)
    {
        switch (value.Kind)
        {
            case NativeKind.Binary or NativeKind.LongBinary or NativeKind.Guid when value.Bytes is not null:
                bytes = value.Bytes;
                return true;
            case NativeKind.Text when value.Text is not null:
                bytes = Encoding.Unicode.GetBytes(value.Text);
                return true;
            default:
                bytes = null;
                return false;
        }
    }

    private static bool TryFormatAsString(in NativeValue value, out string? text)
    {
        switch (value.Kind)
        {
            case NativeKind.Text:
                text = value.Text ?? string.Empty;
                return true;
            case NativeKind.Boolean:
                text = value.Boolean ? "True" : "False";
                return true;
            case NativeKind.Byte or NativeKind.Integer or NativeKind.Long or NativeKind.BigInt:
                text = value.Integer.ToString(CultureInfo.InvariantCulture);
                return true;
            case NativeKind.Single:
                text = BitConverter.UInt32BitsToSingle((uint)value.Bits).ToString("R", CultureInfo.InvariantCulture);
                return true;
            case NativeKind.Double:
                text = BitConverter.UInt64BitsToDouble(value.Bits).ToString("R", CultureInfo.InvariantCulture);
                return true;
            case NativeKind.Currency:
                text = decimal.FromOACurrency(value.Integer).ToString(CultureInfo.InvariantCulture);
                return true;
            case NativeKind.DateTime:
            {
                double oa = BitConverter.UInt64BitsToDouble(value.Bits);
                if (!ScalarFormat.TryDateToUDate(oa, out OleUDate ud, out _))
                {
                    text = null;
                    return false;
                }
                text = string.Create(CultureInfo.InvariantCulture, $"{ud.St.Year:D4}-{ud.St.Month:D2}-{ud.St.Day:D2}T{ud.St.Hour:D2}:{ud.St.Minute:D2}:{ud.St.Second:D2}");
                return true;
            }
            case NativeKind.Guid when value.Bytes is { Length: 16 }:
                text = new Guid(value.Bytes).ToString("B").ToUpperInvariant();
                return true;
            case NativeKind.Decimal:
                text = FormatNativeDecimal(value.Decimal);
                return true;
            case NativeKind.Binary or NativeKind.LongBinary when value.Bytes is not null:
                text = Convert.ToHexString(value.Bytes);
                return true;
            default:
                text = null;
                return false;
        }
    }

    private static string FormatNativeDecimal(NativeDecimal nd)
    {
        string digits = nd.Magnitude.ToString(CultureInfo.InvariantCulture);
        if (nd.Scale > 0)
        {
            if (digits.Length <= nd.Scale)
            {
                digits = new string('0', nd.Scale - digits.Length + 1) + digits;
            }
            digits = digits.Insert(digits.Length - nd.Scale, ".");
        }
        return (nd.Negative && nd.Magnitude != 0) ? "-" + digits : digits;
    }

    private static ExtractStatus TryExtractSignedInt128(in NativeValue value, out Int128 result)
    {
        // Safe finite double bounds strictly inside Int128 (|x| < 1e38 < 1.701e38) so casts never wrap to Int128.MinValue.
        const double SafeInt128Limit = 1e38;
        switch (value.Kind)
        {
            case NativeKind.Boolean:
                result = value.Boolean ? -1 : 0;
                return ExtractStatus.Ok;
            case NativeKind.Byte or NativeKind.Integer or NativeKind.Long or NativeKind.BigInt:
                result = value.Integer;
                return ExtractStatus.Ok;
            case NativeKind.Currency:
                result = (Int128)Math.Round(decimal.FromOACurrency(value.Integer), MidpointRounding.ToEven);
                return ExtractStatus.Ok;
            case NativeKind.Single:
            {
                float f = BitConverter.UInt32BitsToSingle((uint)value.Bits);
                if (!float.IsFinite(f)) { result = 0; return ExtractStatus.Overflow; }
                double rounded = Math.Round(f, MidpointRounding.ToEven);
                if (rounded < -SafeInt128Limit || rounded > SafeInt128Limit) { result = 0; return ExtractStatus.Overflow; }
                result = (Int128)rounded;
                return ExtractStatus.Ok;
            }
            case NativeKind.Double:
            {
                double d = BitConverter.UInt64BitsToDouble(value.Bits);
                if (!double.IsFinite(d)) { result = 0; return ExtractStatus.Overflow; }
                double rounded = Math.Round(d, MidpointRounding.ToEven);
                if (rounded < -SafeInt128Limit || rounded > SafeInt128Limit) { result = 0; return ExtractStatus.Overflow; }
                result = (Int128)rounded;
                return ExtractStatus.Ok;
            }
            case NativeKind.Decimal:
            {
                ExtractStatus decSt = TryExtractDecimal(in value, out decimal dec);
                if (decSt == ExtractStatus.Ok)
                {
                    result = (Int128)Math.Round(dec, MidpointRounding.ToEven);
                    return ExtractStatus.Ok;
                }
                result = 0;
                return decSt;
            }
            case NativeKind.Text:
                if (Int128.TryParse(value.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out Int128 parsed))
                {
                    result = parsed;
                    return ExtractStatus.Ok;
                }
                result = 0;
                return ExtractStatus.CantConvert;
            default:
                result = 0;
                return ExtractStatus.CantConvert;
        }
    }

    private static bool TryExtractDouble(in NativeValue value, out double result)
    {
        switch (value.Kind)
        {
            case NativeKind.Boolean:
                result = value.Boolean ? -1d : 0d;
                return true;
            case NativeKind.Byte or NativeKind.Integer or NativeKind.Long or NativeKind.BigInt:
                result = value.Integer;
                return true;
            case NativeKind.Single:
                result = BitConverter.UInt32BitsToSingle((uint)value.Bits);
                return true;
            case NativeKind.Double or NativeKind.DateTime:
                result = BitConverter.UInt64BitsToDouble(value.Bits);
                return true;
            case NativeKind.Currency:
                result = (double)decimal.FromOACurrency(value.Integer);
                return true;
            case NativeKind.Decimal:
                result = double.Parse(FormatNativeDecimal(value.Decimal), CultureInfo.InvariantCulture);
                return true;
            case NativeKind.Text when double.TryParse(value.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed):
                result = parsed;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static ExtractStatus TryExtractDecimal(in NativeValue value, out decimal result)
    {
        switch (value.Kind)
        {
            case NativeKind.Boolean:
                result = value.Boolean ? -1m : 0m;
                return ExtractStatus.Ok;
            case NativeKind.Byte or NativeKind.Integer or NativeKind.Long or NativeKind.BigInt:
                result = value.Integer;
                return ExtractStatus.Ok;
            case NativeKind.Currency:
                result = decimal.FromOACurrency(value.Integer);
                return ExtractStatus.Ok;
            case NativeKind.Single:
            {
                float f = BitConverter.UInt32BitsToSingle((uint)value.Bits);
                if (!float.IsFinite(f)) { result = 0; return ExtractStatus.Overflow; }
                try { result = (decimal)f; return ExtractStatus.Ok; } catch (OverflowException) { result = 0; return ExtractStatus.Overflow; }
            }
            case NativeKind.Double:
            {
                double d = BitConverter.UInt64BitsToDouble(value.Bits);
                if (!double.IsFinite(d)) { result = 0; return ExtractStatus.Overflow; }
                try { result = (decimal)d; return ExtractStatus.Ok; } catch (OverflowException) { result = 0; return ExtractStatus.Overflow; }
            }
            case NativeKind.Decimal:
            {
                NativeDecimal nd = value.Decimal;
                if (nd.Scale > 28 || (nd.Magnitude >> 96) != 0)
                {
                    result = 0;
                    return ExtractStatus.Overflow;
                }
                int lo = unchecked((int)(uint)nd.Magnitude);
                int mid = unchecked((int)(uint)(nd.Magnitude >> 32));
                int hi = unchecked((int)(uint)(nd.Magnitude >> 64));
                result = new decimal(lo, mid, hi, nd.Negative && nd.Magnitude != 0, nd.Scale);
                return ExtractStatus.Ok;
            }
            case NativeKind.Text:
                if (decimal.TryParse(value.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsed))
                {
                    result = parsed;
                    return ExtractStatus.Ok;
                }
                result = 0;
                return ExtractStatus.CantConvert;
            default:
                result = 0;
                return ExtractStatus.CantConvert;
        }
    }

    private static NativeDecimal FromClrDecimal(decimal dec)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(dec, bits);
        uint lo = unchecked((uint)bits[0]);
        uint mid = unchecked((uint)bits[1]);
        uint hi = unchecked((uint)bits[2]);
        bool negative = (bits[3] & int.MinValue) != 0;
        byte scale = (byte)((bits[3] >> 16) & 0x7F);
        UInt128 mag = ((UInt128)hi << 64) | ((UInt128)mid << 32) | lo;
        return new NativeDecimal(negative && mag != 0, mag, scale);
    }
}

/// <summary>8-byte <see cref="RowId"/> bookmark encoding for <c>IRowsetLocate</c> and ordinal 0.</summary>
internal static class OleDbBookmark
{
    public static void Encode(RowId rowId, Span<byte> dest)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(dest[..4], rowId.Page);
        dest[4] = rowId.Row;
        dest[5] = 0;
        dest[6] = 0;
        dest[7] = 0;
    }

    public static bool TryDecode(ReadOnlySpan<byte> bytes, out RowId rowId)
    {
        if (bytes.Length != 8 || bytes[5] != 0 || bytes[6] != 0 || bytes[7] != 0)
        {
            rowId = default;
            return false;
        }
        uint page = BinaryPrimitives.ReadUInt32LittleEndian(bytes[..4]);
        byte row = bytes[4];
        rowId = new RowId(page, row);
        return true;
    }
}
