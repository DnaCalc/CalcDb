using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using CalcDb.Com.Com;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Sql;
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

    public static OleDbColumnSchema[] Build(TableDefinition table, bool includeBookmark, bool writable = false)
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
            if (writable && !col.IsAutoNumber && col.CalculatedResultType is null)
            {
                flags |= OleDbConstants.DBCOLUMNFLAGS_WRITE;
            }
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

    public static OleDbColumnSchema[] BuildFromSelect(IReadOnlyList<ResultColumn> selectColumns, bool includeBookmark)
    {
        int offset = includeBookmark ? 1 : 0;
        var result = new OleDbColumnSchema[selectColumns.Count + offset];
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

        for (int i = 0; i < selectColumns.Count; i++)
        {
            ResultColumn rc = selectColumns[i];
            ushort dbType;
            ulong colSize;
            byte prec;
            byte scale;
            uint flags;
            ColumnDescriptor? srcCol = rc.SourceColumn?.Column;
            if (srcCol is not null && rc.Origin is ColumnOrigin.BaseColumn or ColumnOrigin.GroupKey)
            {
                byte eff = srcCol.CalculatedResultType ?? srcCol.TypeCode;
                (dbType, colSize, prec, scale, flags) = MapColumnType(srcCol, eff);
            }
            else
            {
                (dbType, colSize, prec, scale, flags) = MapDaoFieldType(rc.FieldType, rc.Size, rc.DecimalPrecision, rc.DecimalScale);
            }

            result[i + offset] = new OleDbColumnSchema(
                Ordinal: (ulong)(i + 1),
                Name: rc.Name,
                DbType: dbType,
                ColumnSize: colSize,
                Precision: prec,
                Scale: scale,
                Flags: flags,
                SourceColumn: srcCol);
        }

        return result;
    }

    internal static (ushort DbType, ulong Size, byte Precision, byte Scale, uint Flags) MapDaoFieldType(
        int? daoType,
        int? size = null,
        byte? decPrec = null,
        byte? decScale = null)
    {
        uint nullable = OleDbConstants.DBCOLUMNFLAGS_ISNULLABLE | OleDbConstants.DBCOLUMNFLAGS_MAYBENULL;
        uint fixedFlags = OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH | nullable;
        return daoType switch
        {
            1 => (OleDbConstants.DBTYPE_BOOL, 2, 0, 0, OleDbConstants.DBCOLUMNFLAGS_ISFIXEDLENGTH),
            2 => (OleDbConstants.DBTYPE_UI1, 1, 3, 0, fixedFlags),
            3 => (OleDbConstants.DBTYPE_I2, 2, 5, 0, fixedFlags),
            4 => (OleDbConstants.DBTYPE_I4, 4, 10, 0, fixedFlags),
            5 => (OleDbConstants.DBTYPE_CY, 8, 19, 4, fixedFlags),
            6 => (OleDbConstants.DBTYPE_R4, 4, 7, 0, fixedFlags),
            7 => (OleDbConstants.DBTYPE_R8, 8, 15, 0, fixedFlags),
            8 => (OleDbConstants.DBTYPE_DATE, 8, 0, 0, fixedFlags),
            9 => (OleDbConstants.DBTYPE_BYTES, (ulong)Math.Max(size ?? 255, 0), 0, 0, nullable),
            10 => (OleDbConstants.DBTYPE_WSTR, (ulong)Math.Max(size ?? 255, 0), 0, 0, nullable),
            11 => (OleDbConstants.DBTYPE_BYTES, 1073741823UL, 0, 0, OleDbConstants.DBCOLUMNFLAGS_ISLONG | nullable),
            12 => (OleDbConstants.DBTYPE_WSTR, 536870910UL, 0, 0, OleDbConstants.DBCOLUMNFLAGS_ISLONG | nullable),
            15 => (OleDbConstants.DBTYPE_GUID, 16, 0, 0, fixedFlags),
            16 => (OleDbConstants.DBTYPE_I8, 8, 19, 0, fixedFlags),
            20 => (OleDbConstants.DBTYPE_NUMERIC, 19, decPrec ?? 18, decScale ?? 0, fixedFlags),
            _ => (OleDbConstants.DBTYPE_VARIANT, 24, 0, 0, nullable),
        };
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
    OleDbColumnSchema? Schema,
    ushort BaseTargetType,
    bool BindValue,
    bool BindLength,
    bool BindStatus);

/// <summary>Owned compiled accessor plan with refcount and explicit parameter-set stride (II-14 §28; <c>OLE-ACCESS</c>).</summary>
internal sealed class CompiledAccessor
{
    public CompiledAccessor(nuint handle, uint flags, ulong rowSize, CompiledBinding[] bindings)
    {
        Handle = handle;
        Flags = flags;
        RowSize = rowSize;
        Bindings = bindings;
        RefCount = 1;
    }

    public nuint Handle { get; }
    public uint Flags { get; }
    /// <summary>Explicit caller-declared parameter-set stride (<c>cbRowSize</c>); used ONLY for <c>DBPARAMS</c>, never invented as a <c>GetData</c> row bound.</summary>
    public ulong RowSize { get; }
    public CompiledBinding[] Bindings { get; }
    public uint RefCount { get; set; }

    public bool IsRowAccessor => (Flags & OleDbConstants.DBACCESSOR_ROWDATA) != 0;
    public bool IsParameterAccessor => (Flags & OleDbConstants.DBACCESSOR_PARAMETERDATA) != 0;
    public bool IsInherited => (Flags & OleDbConstants.DBACCESSOR_INHERITED) != 0;
}

/// <summary>Staged input intent decoded from one consumer binding before mutation or command execution (II-14 §28).</summary>
internal enum OleDbInputIntent : byte
{
    Value = 0,
    Null = 1,
    Default = 2,
    Ignore = 3,
    Error = 4,
}

/// <summary>One staged input value read from a consumer buffer prior to writing output status cells (II-14 §28).</summary>
internal struct OleDbStagedInput
{
    public int BindingIndex;
    public ulong Ordinal;
    public OleDbInputIntent Intent;
    public NativeValue Value;
    public uint OutputStatus;
    public string? ErrorDetail;
}

/// <summary>
/// Rowset- or command-scoped <c>IAccessor</c> table and guarded x64 bound-row / parameter buffer transfer engine
/// (W-L5/factory-rowset &amp; W-L5/commands-updates-consumers; II-14 §28, Figure F-177; R-OLEDB-1 <c>OLE-ACCESS</c>,
/// <c>OLE-BUFFER</c>, <c>OLE-PARAM</c>, <c>OLE-STREAM</c>; <c>T-PLAT-53/54/57</c>).
/// </summary>
internal sealed unsafe class OleDbAccessorManager
{
    private static long s_nextHandle;

    private readonly OleDbColumnSchema[]? _columns;
    private readonly bool _hasBookmark;
    private readonly bool _allowParameterAccessors;
    private readonly Dictionary<nuint, CompiledAccessor> _accessors = [];

    public OleDbAccessorManager(OleDbColumnSchema[]? columns, bool hasBookmark, bool allowParameterAccessors = false)
    {
        _columns = columns;
        _hasBookmark = hasBookmark;
        _allowParameterAccessors = allowParameterAccessors;
    }

    public int LiveAccessorCount => _accessors.Count;

    public void InvalidateAll() => _accessors.Clear();

    public bool TryGet(nuint handle, out CompiledAccessor? accessor) => _accessors.TryGetValue(handle, out accessor);

    /// <summary>
    /// Inherit valid command <c>DBACCESSOR_ROWDATA</c> accessors into a newly produced rowset (II-14 §28),
    /// binding each deferred command binding to the rowset's actual schema and tagging handles with
    /// <c>DBACCESSOR_INHERITED</c>. Handles from unrelated commands or rowsets are never admitted.
    /// </summary>
    public void InheritRowAccessorsFrom(OleDbAccessorManager commandAccessors)
    {
        if (_columns is null)
        {
            return;
        }
        foreach (CompiledAccessor cmdAcc in commandAccessors._accessors.Values)
        {
            if (!cmdAcc.IsRowAccessor)
            {
                continue;
            }
            var rebound = new CompiledBinding[cmdAcc.Bindings.Length];
            bool allValid = true;
            for (int i = 0; i < cmdAcc.Bindings.Length; i++)
            {
                CompiledBinding src = cmdAcc.Bindings[i];
                DbBinding raw = src.RawDeclaration;
                DbObject objCopy = src.CopiedObject ?? default;
                if (src.CopiedObject is not null)
                {
                    raw.Object = &objCopy;
                }
                uint st = ValidateAndCompileBinding(in raw, isParam: false, out CompiledBinding? plan);
                if (st != OleDbConstants.DBBINDSTATUS_OK || plan is null)
                {
                    allValid = false;
                    break;
                }
                rebound[i] = plan;
            }
            if (allValid)
            {
                // Preserve command handle identity on the produced rowset with DBACCESSOR_INHERITED flag.
                _accessors[cmdAcc.Handle] = new CompiledAccessor(
                    cmdAcc.Handle,
                    cmdAcc.Flags | OleDbConstants.DBACCESSOR_INHERITED,
                    cmdAcc.RowSize,
                    rebound);
            }
        }
    }

    public int CreateAccessor(
        uint accessorFlags,
        ulong bindingCount,
        DbBinding* bindings,
        ulong cbRowSize,
        nuint* accessorOut,
        uint* statusesOut)
    {
        if (accessorOut is null)
        {
            return HResults.E_INVALIDARG;
        }
        *accessorOut = OleDbConstants.DB_NULL_HACCESSOR;

        if (bindingCount > 0 && bindings is null)
        {
            return HResults.E_INVALIDARG;
        }

        // Validate accessor flags:
        // - Rowsets admit DBACCESSOR_ROWDATA (with optional DBACCESSOR_OPTIMIZED).
        // - Commands admit DBACCESSOR_PARAMETERDATA and/or DBACCESSOR_ROWDATA (with optional DBACCESSOR_OPTIMIZED).
        uint allowedMask = OleDbConstants.DBACCESSOR_ROWDATA | OleDbConstants.DBACCESSOR_OPTIMIZED;
        if (_allowParameterAccessors)
        {
            allowedMask |= OleDbConstants.DBACCESSOR_PARAMETERDATA;
        }

        bool isRow = (accessorFlags & OleDbConstants.DBACCESSOR_ROWDATA) != 0;
        bool isParam = (accessorFlags & OleDbConstants.DBACCESSOR_PARAMETERDATA) != 0;
        if ((!isRow && !isParam) || (isRow && isParam) || (accessorFlags & ~allowedMask) != 0)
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
            uint status = ValidateAndCompileBinding(in b, isParam, out CompiledBinding? plan);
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
        // Per II-14 §28 & R-OLEDB-1: cbRowSize is stored for parameter-set strides, NEVER invented as a GetData row bound.
        _accessors[handle] = new CompiledAccessor(handle, accessorFlags, isParam ? cbRowSize : 0, compiled);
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

    private uint ValidateAndCompileBinding(in DbBinding b, bool isParam, out CompiledBinding? plan)
    {
        plan = null;

        // 1. Validate ordinal:
        //    - Parameter bindings: 1-based ordinal (>= 1).
        //    - Rowset bindings with known schema: validate against _columns.
        //    - Command row bindings before prepare (_columns is null): defer metadata validation per II-14 §28.
        OleDbColumnSchema? schema = null;
        if (isParam)
        {
            if (b.Ordinal == 0)
            {
                return OleDbConstants.DBBINDSTATUS_BADORDINAL;
            }
        }
        else if (_columns is not null)
        {
            schema = FindColumn(b.Ordinal);
            if (schema is null)
            {
                return OleDbConstants.DBBINDSTATUS_BADORDINAL;
            }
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

        // 3. Validate eParamIO:
        //    - Row accessors must have DBPARAMIO_NOTPARAM (0).
        //    - Parameter accessors must have DBPARAMIO_INPUT (1) or DBPARAMIO_OUTPUT (2) / INPUT|OUTPUT (3);
        //      Access '?' commands refuse OUTPUT/INOUT at Execute with DB_E_ERRORSOCCURRED (r-oledb-odbc/param-edge).
        if (!isParam)
        {
            if (b.ParamIO != OleDbConstants.DBPARAMIO_NOTPARAM)
            {
                return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
            }
        }
        else
        {
            const uint ValidParamIO = OleDbConstants.DBPARAMIO_INPUT | OleDbConstants.DBPARAMIO_OUTPUT;
            if (b.ParamIO == 0 || (b.ParamIO & ~ValidParamIO) != 0)
            {
                return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
            }
        }

        // 4. Validate dwMemOwner (CLIENTOWNED only; PROVIDEROWNED without BYREF is BADBINDINFO per OLE DB spec).
        if (b.MemOwner != OleDbConstants.DBMEMOWNER_CLIENTOWNED)
        {
            return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
        }

        // 5. Reject unsupported type modifiers (BYREF / VECTOR / ARRAY / RESERVED).
        if ((b.Type & (OleDbConstants.DBTYPE_BYREF | OleDbConstants.DBTYPE_VECTOR | OleDbConstants.DBTYPE_ARRAY | OleDbConstants.DBTYPE_RESERVED)) != 0)
        {
            return OleDbConstants.DBBINDSTATUS_UNSUPPORTEDCONVERSION;
        }

        ushort targetType = b.Type;
        if (targetType == OleDbConstants.DBTYPE_IUNKNOWN)
        {
            // W-L5/commands-updates-consumers (wqqp; T-PLAT-57, OLE-STREAM): ISequentialStream storage bindings.
            if (b.Object is not null)
            {
                if ((b.Object->Flags & ~OleDbConstants.STGM_SUPPORTED_MASK) != 0)
                {
                    return OleDbConstants.DBBINDSTATUS_BADSTORAGEFLAGS;
                }
                if (b.Object->Iid != OleDbIids.ISequentialStream && b.Object->Iid != ComIids.IUnknown)
                {
                    return OleDbConstants.DBBINDSTATUS_NOINTERFACE;
                }
            }
            if (schema is not null && (schema.IsBookmark || (schema.DbType is not (OleDbConstants.DBTYPE_WSTR or OleDbConstants.DBTYPE_BYTES or OleDbConstants.DBTYPE_STR))))
            {
                return OleDbConstants.DBBINDSTATUS_UNSUPPORTEDCONVERSION;
            }
        }
        else
        {
            if (b.Object is not null)
            {
                return OleDbConstants.DBBINDSTATUS_BADBINDINFO;
            }

            if (!IsSupportedTargetType(targetType))
            {
                return OleDbConstants.DBBINDSTATUS_UNSUPPORTEDCONVERSION;
            }
            if (schema is not null && !IsConversionAllowed(schema, targetType))
            {
                return OleDbConstants.DBBINDSTATUS_UNSUPPORTEDCONVERSION;
            }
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
        if (_columns is null)
        {
            return null;
        }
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

    internal static bool CanConvert(ushort fromType, ushort toType, uint flags)
    {
        const uint ValidFlags = OleDbConstants.DBCONVERTFLAGS_PARAMETER | OleDbConstants.DBCONVERTFLAGS_ISLONG
            | OleDbConstants.DBCONVERTFLAGS_ISFIXEDLENGTH | OleDbConstants.DBCONVERTFLAGS_FROMVARIANT;
        if ((flags & ~ValidFlags) != 0)
        {
            return false;
        }
        if (fromType == OleDbConstants.DBTYPE_IUNKNOWN || toType == OleDbConstants.DBTYPE_IUNKNOWN)
        {
            ushort other = fromType == OleDbConstants.DBTYPE_IUNKNOWN ? toType : fromType;
            return other is OleDbConstants.DBTYPE_IUNKNOWN or OleDbConstants.DBTYPE_WSTR or OleDbConstants.DBTYPE_STR or OleDbConstants.DBTYPE_BYTES;
        }
        if (!IsSupportedTargetType(fromType) || !IsSupportedTargetType(toType))
        {
            return false;
        }
        var dummy = new OleDbColumnSchema(1, string.Empty, fromType, 0, 0, 0, 0, null);
        return IsConversionAllowed(dummy, toType);
    }

    internal static int? FixedTypeByteSize(ushort dbType) => dbType switch
    {
        OleDbConstants.DBTYPE_I1 or OleDbConstants.DBTYPE_UI1 => 1,
        OleDbConstants.DBTYPE_I2 or OleDbConstants.DBTYPE_UI2 or OleDbConstants.DBTYPE_BOOL => 2,
        OleDbConstants.DBTYPE_I4 or OleDbConstants.DBTYPE_UI4 or OleDbConstants.DBTYPE_R4 => 4,
        OleDbConstants.DBTYPE_I8 or OleDbConstants.DBTYPE_UI8 or OleDbConstants.DBTYPE_R8
            or OleDbConstants.DBTYPE_CY or OleDbConstants.DBTYPE_DATE or OleDbConstants.DBTYPE_BSTR
            or OleDbConstants.DBTYPE_IUNKNOWN => 8,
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

            if (binding.Schema!.IsBookmark)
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

            PublishBindingResult(binding, status, length, pData, ref succeeded, ref failed, ref unboundTruncation);
        }

        if (failed == 0 && !unboundTruncation)
        {
            return HResults.S_OK;
        }
        return succeeded > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    /// <summary>
    /// Execute a compiled accessor plan against a materialized row of <see cref="NativeValue"/> cells (used for
    /// SQL <c>SELECT</c> rowsets, <c>IDBSchemaRowset</c>, and deferred pending/original <c>IRowsetUpdate</c> values).
    /// </summary>
    public static int ExecuteGetDataFromValues(CompiledAccessor accessor, RowId? bookmarkRowId, ReadOnlySpan<NativeValue> values, byte* pData)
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

            if (binding.Schema!.IsBookmark)
            {
                if (bookmarkRowId is { } rid)
                {
                    status = WriteBookmarkBinding(binding, rid, pData, out length);
                }
                else
                {
                    status = OleDbConstants.DBSTATUS_E_UNAVAILABLE;
                }
            }
            else
            {
                int colIdx = (int)(binding.Schema.Ordinal - 1);
                if (colIdx < 0 || colIdx >= values.Length)
                {
                    status = OleDbConstants.DBSTATUS_E_UNAVAILABLE;
                }
                else
                {
                    NativeValue fieldVal = values[colIdx];
                    status = WriteFieldBinding(binding, in fieldVal, pData, out length);
                }
            }

            PublishBindingResult(binding, status, length, pData, ref succeeded, ref failed, ref unboundTruncation);
        }

        if (failed == 0 && !unboundTruncation)
        {
            return HResults.S_OK;
        }
        return succeeded > 0 ? OleDbHResults.DB_S_ERRORSOCCURRED : OleDbHResults.DB_E_ERRORSOCCURRED;
    }

    private static void PublishBindingResult(
        CompiledBinding binding,
        uint status,
        ulong length,
        byte* pData,
        ref int succeeded,
        ref int failed,
        ref bool unboundTruncation)
    {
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
            return;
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

            case OleDbConstants.DBTYPE_IUNKNOWN:
                return WriteSequentialStream(binding, in value, pData, out length);

            default:
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }
    }

    private static uint WriteSequentialStream(CompiledBinding binding, in NativeValue value, byte* pData, out ulong length)
    {
        byte[] payload;
        if (value.Kind == NativeKind.Text)
        {
            payload = Encoding.Unicode.GetBytes(value.Text ?? string.Empty);
        }
        else if (value.Kind is NativeKind.Binary or NativeKind.LongBinary && value.Bytes is not null)
        {
            payload = (byte[])value.Bytes.Clone();
        }
        else if (TryGetRawBytes(in value, out byte[]? raw) && raw is not null)
        {
            payload = (byte[])raw.Clone();
        }
        else
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }

        length = (ulong)payload.Length;
        if (!binding.BindValue)
        {
            return OleDbConstants.DBSTATUS_S_OK;
        }

        Guid requestedIid = binding.CopiedObject is { } obj ? obj.Iid : OleDbIids.ISequentialStream;
        nint streamPtr = 0;
        int hr = OleDbSequentialStreamObject.Create(payload, requestedIid, &streamPtr);
        if (hr < 0 || streamPtr == 0)
        {
            length = 0;
            return OleDbConstants.DBSTATUS_E_CANTCREATE;
        }
        Unsafe.WriteUnaligned(pData + binding.RawDeclaration.ObValue, streamPtr);
        return OleDbConstants.DBSTATUS_S_OK;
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

    private static string DecodeWindowsAcp(byte* src, int byteCount)
    {
        if (byteCount <= 0)
        {
            return string.Empty;
        }
        int needed = OleDbTaskMem.MultiByteToWideChar(0 /* CP_ACP */, 0, src, byteCount, null, 0);
        if (needed <= 0)
        {
            return Encoding.Latin1.GetString(src, byteCount);
        }
        char[] chars = new char[needed];
        fixed (char* pDst = chars)
        {
            _ = OleDbTaskMem.MultiByteToWideChar(0 /* CP_ACP */, 0, src, byteCount, pDst, needed);
        }
        return new string(chars);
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
        byte prec = binding.RawDeclaration.Precision != 0 ? binding.RawDeclaration.Precision : (binding.Schema?.Precision ?? 0);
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

    // =========================================================================
    // Input transfer (ICommand::Execute DBPARAMS & IRowsetChange::SetData/InsertRow)
    // II-14 §28, T-PLAT-54/56/57, R-OLEDB-1 OLE-PARAM / OLE-UPDATE / OLE-STREAM
    // =========================================================================

    /// <summary>
    /// Phase 1 of input transfer: reads ALL consumer input bindings at <paramref name="pData"/> + <paramref name="setOffset"/>
    /// (including deferred <c>DBTYPE_IUNKNOWN</c> / <c>ISequentialStream</c> values strictly outside engine latches)
    /// WITHOUT writing any output status cells yet, so status writes never clobber input bytes still needed later
    /// in the same call (II-14 §28).
    /// </summary>
    public static void ExecuteReadInput(
        CompiledAccessor accessor,
        byte* pData,
        ulong setOffset,
        OleDbStagedInput[] stagedOut,
        out bool anyError,
        bool treatStreamAsTextByDefault = false,
        Func<ulong, bool>? isTextTarget = null)
    {
        anyError = false;
        byte* rowBase = pData + setOffset;

        for (int i = 0; i < accessor.Bindings.Length; i++)
        {
            CompiledBinding binding = accessor.Bindings[i];
            ref OleDbStagedInput slot = ref stagedOut[i];
            slot = new OleDbStagedInput
            {
                BindingIndex = i,
                Ordinal = binding.RawDeclaration.Ordinal,
                Intent = OleDbInputIntent.Value,
                Value = NativeValue.Null,
                OutputStatus = OleDbConstants.DBSTATUS_S_OK,
            };

            uint inputStatus = OleDbConstants.DBSTATUS_S_OK;
            if (binding.BindStatus)
            {
                inputStatus = Unsafe.ReadUnaligned<uint>(rowBase + binding.RawDeclaration.ObStatus);
            }

            switch (inputStatus)
            {
                case OleDbConstants.DBSTATUS_S_ISNULL:
                    slot.Intent = OleDbInputIntent.Null;
                    slot.Value = NativeValue.Null;
                    slot.OutputStatus = OleDbConstants.DBSTATUS_S_ISNULL;
                    continue;

                case OleDbConstants.DBSTATUS_S_DEFAULT:
                    slot.Intent = OleDbInputIntent.Default;
                    slot.Value = NativeValue.Null;
                    slot.OutputStatus = OleDbConstants.DBSTATUS_S_DEFAULT;
                    continue;

                case OleDbConstants.DBSTATUS_S_IGNORE:
                    slot.Intent = OleDbInputIntent.Ignore;
                    slot.Value = NativeValue.Null;
                    slot.OutputStatus = OleDbConstants.DBSTATUS_S_IGNORE;
                    continue;

                case OleDbConstants.DBSTATUS_S_OK:
                    break;

                default:
                    slot.Intent = OleDbInputIntent.Error;
                    slot.OutputStatus = OleDbConstants.DBSTATUS_E_BADSTATUS;
                    slot.ErrorDetail = $"Invalid input DBSTATUS {inputStatus} at binding ordinal {binding.RawDeclaration.Ordinal}.";
                    anyError = true;
                    continue;
            }

            if (!binding.BindValue)
            {
                slot.Intent = OleDbInputIntent.Error;
                slot.OutputStatus = OleDbConstants.DBSTATUS_E_BADACCESSOR;
                slot.ErrorDetail = $"Binding ordinal {binding.RawDeclaration.Ordinal} does not bind DBPART_VALUE.";
                anyError = true;
                continue;
            }

            bool expectTextStream = isTextTarget is not null
                ? isTextTarget(binding.RawDeclaration.Ordinal)
                : (binding.Schema is not null ? binding.Schema.DbType is OleDbConstants.DBTYPE_WSTR or OleDbConstants.DBTYPE_STR : treatStreamAsTextByDefault);

            uint readStatus = ReadSingleInputValue(binding, rowBase, expectTextStream, out NativeValue readVal, out string? detail);
            if (readStatus != OleDbConstants.DBSTATUS_S_OK)
            {
                slot.Intent = OleDbInputIntent.Error;
                slot.OutputStatus = readStatus;
                slot.ErrorDetail = detail ?? $"Failed to read input binding ordinal {binding.RawDeclaration.Ordinal} (DBSTATUS {readStatus}).";
                anyError = true;
                continue;
            }

            slot.Intent = readVal.Kind == NativeKind.Null ? OleDbInputIntent.Null : OleDbInputIntent.Value;
            slot.Value = readVal;
            slot.OutputStatus = OleDbConstants.DBSTATUS_S_OK;
        }
    }

    /// <summary>
    /// Phase 2 of input transfer: publishes output status cells back into the consumer buffer AFTER all input bytes
    /// for the call have already been consumed (II-14 §28).
    /// </summary>
    public static void WriteInputStatuses(
        CompiledAccessor accessor,
        byte* pData,
        ulong setOffset,
        ReadOnlySpan<OleDbStagedInput> staged)
    {
        byte* rowBase = pData + setOffset;
        int count = Math.Min(accessor.Bindings.Length, staged.Length);
        for (int i = 0; i < count; i++)
        {
            CompiledBinding binding = accessor.Bindings[i];
            if (binding.BindStatus)
            {
                Unsafe.WriteUnaligned(rowBase + binding.RawDeclaration.ObStatus, staged[i].OutputStatus);
            }
        }
    }

    private static uint ReadSingleInputValue(
        CompiledBinding binding,
        byte* rowBase,
        bool expectTextStream,
        out NativeValue value,
        out string? detail)
    {
        value = NativeValue.Null;
        detail = null;
        byte* src = rowBase + binding.RawDeclaration.ObValue;
        ulong? declaredLen = binding.BindLength
            ? Unsafe.ReadUnaligned<ulong>(rowBase + binding.RawDeclaration.ObLength)
            : null;

        switch (binding.BaseTargetType)
        {
            case OleDbConstants.DBTYPE_BOOL:
                value = new NativeValue(NativeKind.Boolean) { Boolean = Unsafe.ReadUnaligned<short>(src) != 0 };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_I1:
                value = new NativeValue(NativeKind.Integer) { Integer = Unsafe.ReadUnaligned<sbyte>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_UI1:
                value = new NativeValue(NativeKind.Byte) { Integer = *src };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_I2:
                value = new NativeValue(NativeKind.Integer) { Integer = Unsafe.ReadUnaligned<short>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_UI2:
                value = new NativeValue(NativeKind.Long) { Integer = Unsafe.ReadUnaligned<ushort>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_I4:
                value = new NativeValue(NativeKind.Long) { Integer = Unsafe.ReadUnaligned<int>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_UI4:
                value = new NativeValue(NativeKind.BigInt) { Integer = Unsafe.ReadUnaligned<uint>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_I8:
                value = new NativeValue(NativeKind.BigInt) { Integer = Unsafe.ReadUnaligned<long>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_UI8:
            {
                ulong u = Unsafe.ReadUnaligned<ulong>(src);
                if (u > long.MaxValue)
                {
                    value = NativeValue.Of(new NativeDecimal(false, u, 0));
                }
                else
                {
                    value = new NativeValue(NativeKind.BigInt) { Integer = (long)u };
                }
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case OleDbConstants.DBTYPE_R4:
                value = new NativeValue(NativeKind.Single) { Bits = Unsafe.ReadUnaligned<uint>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_R8:
                value = new NativeValue(NativeKind.Double) { Bits = Unsafe.ReadUnaligned<ulong>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_CY:
                value = new NativeValue(NativeKind.Currency) { Integer = Unsafe.ReadUnaligned<long>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_DATE:
                value = new NativeValue(NativeKind.DateTime) { Bits = Unsafe.ReadUnaligned<ulong>(src) };
                return OleDbConstants.DBSTATUS_S_OK;

            case OleDbConstants.DBTYPE_DBDATE:
            {
                DbDate d = Unsafe.ReadUnaligned<DbDate>(src);
                try
                {
                    double oa = new DateTime(d.Year, d.Month, d.Day).ToOADate();
                    value = new NativeValue(NativeKind.DateTime) { Bits = BitConverter.DoubleToUInt64Bits(oa) };
                    return OleDbConstants.DBSTATUS_S_OK;
                }
                catch (ArgumentOutOfRangeException)
                {
                    detail = $"Invalid DBDATE ({d.Year}-{d.Month}-{d.Day}).";
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
            }

            case OleDbConstants.DBTYPE_DBTIME:
            {
                DbTime t = Unsafe.ReadUnaligned<DbTime>(src);
                try
                {
                    double oa = new DateTime(1899, 12, 30, t.Hour, t.Minute, t.Second).ToOADate();
                    value = new NativeValue(NativeKind.DateTime) { Bits = BitConverter.DoubleToUInt64Bits(oa) };
                    return OleDbConstants.DBSTATUS_S_OK;
                }
                catch (ArgumentOutOfRangeException)
                {
                    detail = $"Invalid DBTIME ({t.Hour}:{t.Minute}:{t.Second}).";
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
            }

            case OleDbConstants.DBTYPE_DBTIMESTAMP:
            {
                DbTimeStamp ts = Unsafe.ReadUnaligned<DbTimeStamp>(src);
                try
                {
                    int ms = (int)Math.Min(ts.Fraction / 1_000_000u, 999u);
                    double oa = new DateTime(ts.Year, ts.Month, ts.Day, ts.Hour, ts.Minute, ts.Second, ms).ToOADate();
                    value = new NativeValue(NativeKind.DateTime) { Bits = BitConverter.DoubleToUInt64Bits(oa) };
                    return OleDbConstants.DBSTATUS_S_OK;
                }
                catch (ArgumentOutOfRangeException)
                {
                    detail = $"Invalid DBTIMESTAMP ({ts.Year}-{ts.Month}-{ts.Day} {ts.Hour}:{ts.Minute}:{ts.Second}).";
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
            }

            case OleDbConstants.DBTYPE_GUID:
            {
                byte[] guidBytes = new byte[16];
                new ReadOnlySpan<byte>(src, 16).CopyTo(guidBytes);
                value = new NativeValue(NativeKind.Guid) { Bytes = guidBytes };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case OleDbConstants.DBTYPE_NUMERIC:
            {
                DbNumeric num = Unsafe.ReadUnaligned<DbNumeric>(src);
                if (num.Scale > 38)
                {
                    detail = $"DB_NUMERIC scale {num.Scale} exceeds 38.";
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
                ReadOnlySpan<byte> valSpan = new ReadOnlySpan<byte>(num.Val, 16);
                ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(valSpan[..8]);
                ulong hi = BinaryPrimitives.ReadUInt64LittleEndian(valSpan[8..]);
                UInt128 mag = ((UInt128)hi << 64) | lo;
                bool negative = num.Sign == 0 && mag != 0;
                value = NativeValue.Of(new NativeDecimal(negative, mag, num.Scale));
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case OleDbConstants.DBTYPE_DECIMAL:
            {
                byte scale = src[2];
                bool negative = (src[3] & 0x80) != 0;
                uint hi32 = Unsafe.ReadUnaligned<uint>(src + 4);
                ulong lo64 = Unsafe.ReadUnaligned<ulong>(src + 8);
                if (scale > 28)
                {
                    detail = $"DECIMAL scale {scale} exceeds 28.";
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
                UInt128 mag = ((UInt128)hi32 << 64) | lo64;
                value = NativeValue.Of(new NativeDecimal(negative && mag != 0, mag, scale));
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case OleDbConstants.DBTYPE_WSTR:
            {
                string text;
                if (declaredLen is { } byteLen)
                {
                    if ((byteLen & 1) != 0 || byteLen > int.MaxValue)
                    {
                        detail = $"Invalid WSTR byte length {byteLen}.";
                        return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                    }
                    int chars = (int)(byteLen / 2);
                    text = chars == 0 ? string.Empty : new string((char*)src, 0, chars);
                }
                else
                {
                    int maxChars = binding.RawDeclaration.MaxLen >= 2
                        ? (int)Math.Min(binding.RawDeclaration.MaxLen / 2, (ulong)int.MaxValue)
                        : int.MaxValue;
                    int len = 0;
                    char* pCh = (char*)src;
                    while (len < maxChars && pCh[len] != '\0')
                    {
                        len++;
                    }
                    text = len == 0 ? string.Empty : new string(pCh, 0, len);
                }
                value = new NativeValue(NativeKind.Text) { Text = text };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case OleDbConstants.DBTYPE_STR:
            {
                int byteCount;
                if (declaredLen is { } byteLen)
                {
                    if (byteLen > int.MaxValue)
                    {
                        detail = $"Invalid STR byte length {byteLen}.";
                        return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                    }
                    byteCount = (int)byteLen;
                }
                else
                {
                    int maxBytes = binding.RawDeclaration.MaxLen > 0
                        ? (int)Math.Min(binding.RawDeclaration.MaxLen, (ulong)int.MaxValue)
                        : int.MaxValue;
                    byteCount = 0;
                    while (byteCount < maxBytes && src[byteCount] != 0)
                    {
                        byteCount++;
                    }
                }
                string text = byteCount == 0 ? string.Empty : DecodeWindowsAcp(src, byteCount);
                value = new NativeValue(NativeKind.Text) { Text = text };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case OleDbConstants.DBTYPE_BSTR:
            {
                nint bstr = Unsafe.ReadUnaligned<nint>(src);
                string text = bstr == 0 ? string.Empty : new string(Bstrs.Chars(bstr));
                value = new NativeValue(NativeKind.Text) { Text = text };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case OleDbConstants.DBTYPE_BYTES:
            {
                ulong len = declaredLen ?? binding.RawDeclaration.MaxLen;
                if (len > int.MaxValue)
                {
                    detail = $"Invalid BYTES length {len}.";
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
                byte[] copy = len == 0 ? [] : new ReadOnlySpan<byte>(src, (int)len).ToArray();
                value = new NativeValue(NativeKind.Binary) { Bytes = copy };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case OleDbConstants.DBTYPE_VARIANT:
            {
                NativeVariant v = Unsafe.ReadUnaligned<NativeVariant>(src);
                if (!TryVariantToNativeValue(in v, isGuid: false, out value))
                {
                    detail = $"Unsupported VARIANT type 0x{v.Vt:X4}.";
                    return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                }
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case OleDbConstants.DBTYPE_IUNKNOWN:
            {
                nint punk = Unsafe.ReadUnaligned<nint>(src);
                if (!OleDbStreamReader.TryReadAll(punk, declaredLen, out byte[] raw, out _, out detail))
                {
                    return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                }
                if (expectTextStream)
                {
                    if ((raw.Length & 1) != 0)
                    {
                        detail = $"Text ISequentialStream byte length {raw.Length} is odd.";
                        return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                    }
                    value = new NativeValue(NativeKind.Text) { Text = raw.Length == 0 ? string.Empty : Encoding.Unicode.GetString(raw) };
                }
                else
                {
                    value = new NativeValue(NativeKind.LongBinary) { Bytes = raw };
                }
                return OleDbConstants.DBSTATUS_S_OK;
            }

            default:
                detail = $"Unsupported input DBTYPE 0x{binding.BaseTargetType:X4}.";
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
        }
    }

    /// <summary>
    /// Coerces a decoded consumer <see cref="NativeValue"/> into the exact <see cref="NativeKind"/> required by
    /// <paramref name="column"/> before handing it to <see cref="CalcDb.Isam.Edit.EditFrame.AssignNative"/>.
    /// </summary>
    public static uint CoerceNativeValueForColumn(ColumnDescriptor column, in NativeValue input, out NativeValue coerced, out string? detail)
    {
        coerced = NativeValue.Null;
        detail = null;
        if (input.Kind == NativeKind.Null)
        {
            coerced = NativeValue.Null;
            return OleDbConstants.DBSTATUS_S_OK;
        }

        byte typeCode = column.CalculatedResultType ?? column.TypeCode;
        switch (typeCode)
        {
            case NativeTypes.Boolean:
                switch (input.Kind)
                {
                    case NativeKind.Boolean: coerced = input; return OleDbConstants.DBSTATUS_S_OK;
                    case NativeKind.Byte or NativeKind.Integer or NativeKind.Long or NativeKind.BigInt:
                        coerced = new NativeValue(NativeKind.Boolean) { Boolean = input.Integer != 0 };
                        return OleDbConstants.DBSTATUS_S_OK;
                    case NativeKind.Text when bool.TryParse(input.Text, out bool b):
                        coerced = new NativeValue(NativeKind.Boolean) { Boolean = b };
                        return OleDbConstants.DBSTATUS_S_OK;
                    case NativeKind.Text when long.TryParse(input.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n):
                        coerced = new NativeValue(NativeKind.Boolean) { Boolean = n != 0 };
                        return OleDbConstants.DBSTATUS_S_OK;
                    default:
                        detail = $"Cannot convert {input.Kind} to Boolean column '{column.Name}'.";
                        return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                }

            case NativeTypes.Byte:
            {
                ExtractStatus st = TryExtractSignedInt128(in input, out Int128 n);
                if (st == ExtractStatus.Overflow) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                if (st != ExtractStatus.Ok) return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                if (n < 0) return OleDbConstants.DBSTATUS_E_SIGNMISMATCH;
                if (n > byte.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                coerced = new NativeValue(NativeKind.Byte) { Integer = (byte)n };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case NativeTypes.Integer:
            {
                ExtractStatus st = TryExtractSignedInt128(in input, out Int128 n);
                if (st == ExtractStatus.Overflow) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                if (st != ExtractStatus.Ok) return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                if (n < short.MinValue || n > short.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                coerced = new NativeValue(NativeKind.Integer) { Integer = (short)n };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case NativeTypes.Long:
            {
                ExtractStatus st = TryExtractSignedInt128(in input, out Int128 n);
                if (st == ExtractStatus.Overflow) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                if (st != ExtractStatus.Ok) return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                if (n < int.MinValue || n > int.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                coerced = new NativeValue(NativeKind.Long) { Integer = (int)n };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case NativeTypes.BigInt:
            {
                ExtractStatus st = TryExtractSignedInt128(in input, out Int128 n);
                if (st == ExtractStatus.Overflow) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                if (st != ExtractStatus.Ok) return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                if (n < long.MinValue || n > long.MaxValue) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                coerced = new NativeValue(NativeKind.BigInt) { Integer = (long)n };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case NativeTypes.Single:
            {
                if (input.Kind == NativeKind.Single) { coerced = input; return OleDbConstants.DBSTATUS_S_OK; }
                if (!TryExtractDouble(in input, out double d)) return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                if (double.IsFinite(d) && (d < -float.MaxValue || d > float.MaxValue)) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                coerced = new NativeValue(NativeKind.Single) { Bits = BitConverter.SingleToUInt32Bits((float)d) };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case NativeTypes.Double:
            {
                if (input.Kind == NativeKind.Double) { coerced = input; return OleDbConstants.DBSTATUS_S_OK; }
                if (!TryExtractDouble(in input, out double d)) return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                coerced = new NativeValue(NativeKind.Double) { Bits = BitConverter.DoubleToUInt64Bits(d) };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case NativeTypes.Currency:
            {
                if (input.Kind == NativeKind.Currency) { coerced = input; return OleDbConstants.DBSTATUS_S_OK; }
                ExtractStatus st = TryExtractDecimal(in input, out decimal dec);
                if (st == ExtractStatus.Overflow) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                if (st != ExtractStatus.Ok) return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                try
                {
                    coerced = new NativeValue(NativeKind.Currency) { Integer = decimal.ToOACurrency(dec) };
                    return OleDbConstants.DBSTATUS_S_OK;
                }
                catch (OverflowException)
                {
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
            }

            case NativeTypes.DateTime:
            {
                if (input.Kind == NativeKind.DateTime) { coerced = input; return OleDbConstants.DBSTATUS_S_OK; }
                if (input.Kind == NativeKind.Double) { coerced = new NativeValue(NativeKind.DateTime) { Bits = input.Bits }; return OleDbConstants.DBSTATUS_S_OK; }
                if (input.Kind == NativeKind.Text && DateTime.TryParse(input.Text, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime dt))
                {
                    try
                    {
                        coerced = new NativeValue(NativeKind.DateTime) { Bits = BitConverter.DoubleToUInt64Bits(dt.ToOADate()) };
                        return OleDbConstants.DBSTATUS_S_OK;
                    }
                    catch (OverflowException)
                    {
                        return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                    }
                }
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
            }

            case NativeTypes.Guid:
            {
                if (input.Kind == NativeKind.Guid && input.Bytes is { Length: 16 }) { coerced = input; return OleDbConstants.DBSTATUS_S_OK; }
                if (input.Kind == NativeKind.Text && Guid.TryParse(input.Text, out Guid g))
                {
                    coerced = new NativeValue(NativeKind.Guid) { Bytes = g.ToByteArray() };
                    return OleDbConstants.DBSTATUS_S_OK;
                }
                return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
            }

            case NativeTypes.Numeric:
            {
                NativeDecimal nd;
                if (input.Kind == NativeKind.Decimal)
                {
                    nd = input.Decimal;
                }
                else
                {
                    ExtractStatus st = TryExtractDecimal(in input, out decimal dec);
                    if (st == ExtractStatus.Overflow) return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                    if (st != ExtractStatus.Ok) return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                    nd = FromClrDecimal(dec);
                }
                byte prec = column.NumericPrecision > 0 ? column.NumericPrecision : (byte)18;
                if (!TryRescaleNativeDecimal(nd, column.NumericScale, prec, out NativeDecimal scaled))
                {
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
                coerced = NativeValue.Of(scaled);
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case NativeTypes.Text or NativeTypes.Memo:
            {
                if (!TryFormatAsString(in input, out string? text))
                {
                    return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                }
                if (typeCode == NativeTypes.Text && column.Length > 0 && text!.Length * 2 > column.Length)
                {
                    detail = $"Text value length ({text.Length}) exceeds column '{column.Name}' capacity ({column.Length / 2}).";
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
                coerced = new NativeValue(NativeKind.Text) { Text = text };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            case NativeTypes.Binary or NativeTypes.Ole:
            {
                if (!TryGetRawBytes(in input, out byte[]? bytes) || bytes is null)
                {
                    return OleDbConstants.DBSTATUS_E_CANTCONVERTVALUE;
                }
                if (typeCode == NativeTypes.Binary && column.Length > 0 && bytes.Length > column.Length)
                {
                    detail = $"Binary length ({bytes.Length}) exceeds column '{column.Name}' capacity ({column.Length}).";
                    return OleDbConstants.DBSTATUS_E_DATAOVERFLOW;
                }
                coerced = bytes.Length == 0
                    ? NativeValue.Null
                    : new NativeValue(typeCode == NativeTypes.Ole ? NativeKind.LongBinary : NativeKind.Binary) { Bytes = bytes };
                return OleDbConstants.DBSTATUS_S_OK;
            }

            default:
                coerced = input;
                return OleDbConstants.DBSTATUS_S_OK;
        }
    }

    /// <summary>Converts a <see cref="NativeValue"/> into an owned <see cref="NativeVariant"/> (caller MUST clear via <see cref="OleDbTaskMem.ClearVariant"/>).</summary>
    public static NativeVariant NativeValueToVariant(in NativeValue value)
    {
        NativeVariant v = default;
        switch (value.Kind)
        {
            case NativeKind.Null:
                v.Vt = (ushort)VarType.Null;
                return v;
            case NativeKind.Boolean:
                return OleDbVariantHelper.FromBool(value.Boolean);
            case NativeKind.Byte:
                v.Vt = (ushort)VarType.UI1;
                *(byte*)&v.Int64 = (byte)value.Integer;
                return v;
            case NativeKind.Integer:
                return OleDbVariantHelper.FromI2((short)value.Integer);
            case NativeKind.Long:
                return OleDbVariantHelper.FromI4((int)value.Integer);
            case NativeKind.BigInt:
                if (value.Integer is >= int.MinValue and <= int.MaxValue)
                {
                    return OleDbVariantHelper.FromI4((int)value.Integer);
                }
                v.Vt = (ushort)VarType.I8;
                v.Int64 = value.Integer;
                return v;
            case NativeKind.Single:
                v.Vt = (ushort)VarType.R4;
                *(uint*)&v.Int64 = (uint)value.Bits;
                return v;
            case NativeKind.Double:
                v.Vt = (ushort)VarType.R8;
                v.Int64 = (long)value.Bits;
                return v;
            case NativeKind.Currency:
                v.Vt = (ushort)VarType.Currency;
                v.Int64 = value.Integer;
                return v;
            case NativeKind.DateTime:
                v.Vt = (ushort)VarType.Date;
                v.Int64 = (long)value.Bits;
                return v;
            case NativeKind.Text:
                return OleDbVariantHelper.FromBstr(value.Text ?? string.Empty);
            case NativeKind.Guid when value.Bytes is { Length: 16 }:
                return OleDbVariantHelper.FromBstr(new Guid(value.Bytes).ToString("B").ToUpperInvariant());
            case NativeKind.Decimal:
            {
                NativeDecimal nd = value.Decimal;
                if (nd.Scale <= TargetDeclarations.WindowsX64.Decimal.MaxScale && (nd.Magnitude >> 96) == 0)
                {
                    return OwnedVariant.DecimalCell(new DecimalValue(nd.Scale, nd.Negative && nd.Magnitude != 0, (uint)(nd.Magnitude >> 64), (ulong)nd.Magnitude));
                }
                return OleDbVariantHelper.FromBstr(FormatNativeDecimal(nd));
            }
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
                    return v;
                }
                catch
                {
                    using OwnedVariant cleanup = OwnedVariant.TakeArray(psa, VarType.UI1);
                    throw;
                }
            }
            default:
                v.Vt = (ushort)VarType.Null;
                return v;
        }
    }

    /// <summary>Converts a borrowed <see cref="NativeVariant"/> (e.g. from <see cref="SelectCursor.Read"/>) into an owned managed <see cref="NativeValue"/>.</summary>
    public static bool TryVariantToNativeValue(in NativeVariant v, bool isGuid, out NativeValue result)
    {
        switch ((VarType)v.Vt)
        {
            case VarType.Empty or VarType.Null:
                result = NativeValue.Null;
                return true;
            case VarType.Bool:
                result = new NativeValue(NativeKind.Boolean) { Boolean = unchecked((short)v.Int64) != 0 };
                return true;
            case VarType.UI1:
                result = new NativeValue(NativeKind.Byte) { Integer = unchecked((byte)v.Int64) };
                return true;
            case VarType.I1:
                result = new NativeValue(NativeKind.Integer) { Integer = unchecked((sbyte)v.Int64) };
                return true;
            case VarType.I2:
                result = new NativeValue(NativeKind.Integer) { Integer = unchecked((short)v.Int64) };
                return true;
            case VarType.UI2:
                result = new NativeValue(NativeKind.Long) { Integer = unchecked((ushort)v.Int64) };
                return true;
            case VarType.I4:
                result = new NativeValue(NativeKind.Long) { Integer = unchecked((int)v.Int64) };
                return true;
            case VarType.UI4:
                result = new NativeValue(NativeKind.BigInt) { Integer = unchecked((uint)v.Int64) };
                return true;
            case VarType.I8:
                result = new NativeValue(NativeKind.BigInt) { Integer = v.Int64 };
                return true;
            case VarType.R4:
                result = new NativeValue(NativeKind.Single) { Bits = unchecked((uint)v.Int64) };
                return true;
            case VarType.R8:
                result = new NativeValue(NativeKind.Double) { Bits = unchecked((ulong)v.Int64) };
                return true;
            case VarType.Currency:
                result = new NativeValue(NativeKind.Currency) { Integer = v.Int64 };
                return true;
            case VarType.Date:
                result = new NativeValue(NativeKind.DateTime) { Bits = unchecked((ulong)v.Int64) };
                return true;
            case VarType.Bstr:
            {
                string s = v.Pointer == 0 ? string.Empty : new string(Bstrs.Chars(v.Pointer));
                if (isGuid && Guid.TryParse(s, out Guid g))
                {
                    result = new NativeValue(NativeKind.Guid) { Bytes = g.ToByteArray() };
                }
                else
                {
                    result = new NativeValue(NativeKind.Text) { Text = s };
                }
                return true;
            }
            case VarType.Decimal:
            {
                fixed (NativeVariant* pv = &v)
                {
                    byte* p = (byte*)pv;
                    byte scale = p[2];
                    bool neg = (p[3] & 0x80) != 0;
                    uint hi32 = Unsafe.ReadUnaligned<uint>(p + 4);
                    ulong lo64 = Unsafe.ReadUnaligned<ulong>(p + 8);
                    UInt128 mag = ((UInt128)hi32 << 64) | lo64;
                    result = NativeValue.Of(new NativeDecimal(neg && mag != 0, mag, scale));
                    return true;
                }
            }
            case VarType.Array | VarType.UI1 when v.Pointer != 0:
            {
                (int Lower, int Count)[] shape = SafeArrays.Shape(v.Pointer);
                if (shape.Length == 1)
                {
                    int len = shape[0].Count;
                    byte[] bytes = len == 0 ? [] : new ReadOnlySpan<byte>(SafeArrays.ElementPointer(v.Pointer, shape[0].Lower), len).ToArray();
                    result = new NativeValue(NativeKind.Binary) { Bytes = bytes };
                    return true;
                }
                result = NativeValue.Null;
                return false;
            }
            default:
                result = NativeValue.Null;
                return false;
        }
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
