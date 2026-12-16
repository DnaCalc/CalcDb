using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Com;

/// <summary>Reading the borrowed arguments of an operation; VARIANT parameters are coerced through the foundation.</summary>
public static unsafe class Args
{
    public static NativeVariant* Cell(nint arg) => (NativeVariant*)arg;

    public static VarType TypeOf(nint arg) => (VarType)Cell(arg)->Vt;

    /// <summary>A BSTR argument's exact text (embedded NUL kept), or null for a null BSTR.</summary>
    public static string? Text(nint arg)
    {
        if (arg == 0)
        {
            return null;
        }
        if (TypeOf(arg) == VarType.Bstr)
        {
            return Cell(arg)->Pointer == 0 ? null : System.Runtime.InteropServices.Marshal.PtrToStringBSTR(Cell(arg)->Pointer);
        }
        using OwnedVariant? text = OwnedVariant.ChangeType(Cell(arg), VarType.Bstr, SessionLocale.Lcid, out _);
        return text is null ? null : System.Runtime.InteropServices.Marshal.PtrToStringBSTR(text.Pointer->Pointer);
    }

    /// <summary>The CalcDb object an argument holds (VT_DISPATCH or VT_UNKNOWN, by value, by reference, or via VT_BYREF|VT_VARIANT), or null for anything else (a foreign object, a string, Nothing, or null ByRef pointer).</summary>
    public static T? ObjectOf<T>(nint arg) where T : ComObject
    {
        if (arg == 0)
        {
            return null;
        }
        NativeVariant* raw = Cell(arg);
        if (((VarType)raw->Vt & VarType.ByRef) != 0 && raw->Pointer == 0)
        {
            return null;
        }
        NativeVariant v = ByRefValues.Dereference(raw);
        nint unknown = (VarType)v.Vt is VarType.Dispatch or VarType.Unknown ? v.Pointer : 0;
        if (unknown == 0)
        {
            return null;
        }
        // A CalcDb wrapper is recognised by its vtable's first entry: CalcDb's DualEntries.QueryInterface or
        // an aggregated wrapper's ComObject.NonDelegating.QueryInterfaceEntry (BUG-CRB-031).
        nint qi = (*(nint**)unknown)[0];
        return qi != DualEntries.QueryInterfaceEntry && qi != ComObject.NonDelegatingQueryInterfaceEntry
            ? null
            : ComObject.Recover<ComObject>(unknown) as T;
    }

    /// <summary>An optional argument coerced to Boolean, <paramref name="omitted"/> when absent, null when it cannot be.</summary>
    public static bool? Bool(nint arg, bool omitted)
    {
        if (arg == 0)
        {
            return omitted;
        }
        using OwnedVariant? b = OwnedVariant.ChangeType(Cell(arg), VarType.Bool, SessionLocale.Lcid, out _);
        return b is null ? null : (short)b.Pointer->Int64 != 0;
    }

    /// <summary>An argument coerced to a 32-bit integer, <paramref name="omitted"/> when absent, null when it cannot be.</summary>
    public static int? Int32(nint arg, int? omitted)
    {
        if (arg == 0)
        {
            return omitted;
        }
        using OwnedVariant? i = OwnedVariant.ChangeType(Cell(arg), VarType.I4, SessionLocale.Lcid, out _);
        return i is null ? null : (int)i.Pointer->Int64;
    }

    /// <summary>
    /// A SQL/source BSTR argument decoded with ACE LPCWSTR semantics
    /// (evidence/r-def-expr-sql/str-sql-text-edge-bytes #7, #14, #21, #28, #84, #91, #98, #105, #126, #180, #185):
    /// reads raw BSTR bytes via <see cref="Bstrs.Bytes"/>, zero-extends an odd trailing byte into the low byte of a UTF-16
    /// code unit (matching COM's trailing NUL wchar terminator), and truncates at the first NUL wchar (<c>'\0'</c>).
    /// Preserves lone surrogates and non-ASCII code units verbatim.
    /// </summary>
    public static string? SqlText(nint arg)
    {
        if (arg == 0)
        {
            return null;
        }
        NativeVariant cell = ByRefValues.Dereference(Cell(arg));
        if ((VarType)cell.Vt == VarType.Bstr)
        {
            return cell.Pointer == 0 ? null : DecodeSqlBstr(cell.Pointer);
        }
        using OwnedVariant? text = OwnedVariant.ChangeType(Cell(arg), VarType.Bstr, SessionLocale.Lcid, out _);
        return text is null || text.Pointer->Pointer == 0 ? null : DecodeSqlBstr(text.Pointer->Pointer);
    }

    private static string DecodeSqlBstr(nint bstr)
    {
        ReadOnlySpan<byte> bytes = Bstrs.Bytes(bstr);
        int byteLen = bytes.Length;
        if (byteLen == 0)
        {
            return "";
        }
        int pairCount = byteLen >> 1;
        bool hasOddByte = (byteLen & 1) != 0;
        int maxChars = pairCount + (hasOddByte ? 1 : 0);
        char[] chars = new char[maxChars];
        int length = 0;
        for (int i = 0; i < pairCount; i++)
        {
            char c = (char)(bytes[i * 2] | (bytes[(i * 2) + 1] << 8));
            if (c == '\0')
            {
                return new string(chars, 0, length);
            }
            chars[length++] = c;
        }
        if (hasOddByte)
        {
            byte tail = bytes[byteLen - 1];
            if (tail != 0)
            {
                chars[length++] = (char)tail;
            }
        }
        return new string(chars, 0, length);
    }
}
