using CalcDb.Foundation;
using CalcDb.Values;

namespace CalcDb.Com.Com;

/// <summary>
/// One-level <c>VT_BYREF</c> dereferencing shared by the DAO and ADO COM adapters (R-ERR-1 ERR-BIND: a by-reference
/// Variant and a typed by-reference value give the by-value result, as <c>DispInvoke</c> does).
/// </summary>
public static unsafe class ByRefValues
{
    public static NativeVariant Dereference(NativeVariant* v)
    {
        var vt = (VarType)v->Vt;
        if ((vt & VarType.ByRef) == 0 || v->Pointer == 0)
        {
            return *v;
        }
        VarType target = vt & ~VarType.ByRef;
        if (target == VarType.Variant)
        {
            return *(NativeVariant*)v->Pointer;
        }
        if ((target & VarType.Array) != 0)
        {
            NativeVariant arrayValue = default;
            arrayValue.Vt = (ushort)target;
            arrayValue.Pointer = *(nint*)v->Pointer;
            return arrayValue;
        }
        NativeVariant value = default;
        switch (target)
        {
            case VarType.Decimal:
                // Copy only the 16-byte DECIMAL layout; an out-of-line DECIMAL referent is 16 bytes, not 24.
                Buffer.MemoryCopy((void*)v->Pointer, &value, 16, 16);
                value.Vt = (ushort)VarType.Decimal;
                return value;
            case VarType.I1:
                value.Int64 = *(sbyte*)v->Pointer;
                break;
            case VarType.UI1:
                value.Int64 = *(byte*)v->Pointer;
                break;
            case VarType.I2 or VarType.Bool:
                value.Int64 = *(short*)v->Pointer;
                break;
            case VarType.UI2:
                value.Int64 = *(ushort*)v->Pointer;
                break;
            case VarType.I4 or VarType.Error or VarType.Int:
                value.Int64 = *(int*)v->Pointer;
                break;
            case VarType.R4 or VarType.UI4 or VarType.UInt:
                value.Int64 = *(uint*)v->Pointer;
                break;
            case VarType.R8 or VarType.Currency or VarType.Date or VarType.I8 or VarType.UI8:
                value.Int64 = *(long*)v->Pointer;
                break;
            case VarType.Bstr or VarType.Dispatch or VarType.Unknown:
                value.Pointer = *(nint*)v->Pointer;
                break;
            default:
                return *v; // the conversion names the rest
        }
        value.Vt = (ushort)target;
        return value;
    }
}
