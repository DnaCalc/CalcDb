using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 85 Track 1 empty <c>[0+0]</c> <c>LongBinary</c> conversion hook tests
/// (<c>r-wire/ado-command-parameters</c> #461/#632 vs <c>r-wire/ado-getrows-tags</c> #296 / DAO <c>AddNew</c>).
/// </summary>
public sealed unsafe class Wave85EmptyLongBinaryTests
{
    private static ColumnDescriptor OleColumn() => new()
    {
        Name = "FOle",
        TypeCode = NativeTypes.Ole,
        PhysicalNumber = 0,
        VariableIndex = 0,
        ColumnId = 0,
        TypeInfo = 0,
        Flags = 0,
        ExtendedFlags = 0,
        FixedOffset = 0,
        Length = 0,
        IsFixed = false,
    };

    [Fact]
    public void Empty_byte_array_into_ole_defaults_to_null_and_opts_in_to_empty_long_binary()
    {
        // Default allowEmptyLongBinary=false preserves DAO AddNew and r-wire/ado-getrows-tags #296 (NativeValue.Null).
        // Opt-in allowEmptyLongBinary=true supports r-wire/ado-command-parameters #461/#632 (non-null 0-byte LongBinary).
        ColumnDescriptor ole = OleColumn();
        nint arr = SafeArrays.Create(VarType.UI1, (0, 0));
        try
        {
            var incoming = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };

            ConversionResult defaultResult = AssignmentConversion.Convert(in incoming, ole, 1033u);
            Assert.True(defaultResult.Succeeded);
            Assert.Equal(NativeKind.Null, defaultResult.Value.Kind);

            ConversionResult optInResult = AssignmentConversion.Convert(in incoming, ole, 1033u, allowEmptyLongBinary: true);
            Assert.True(optInResult.Succeeded);
            Assert.Equal(NativeKind.LongBinary, optInResult.Value.Kind);
            Assert.NotNull(optInResult.Value.Bytes);
            Assert.Empty(optInResult.Value.Bytes!);
        }
        finally
        {
            using OwnedVariant owned = OwnedVariant.TakeArray(arr, VarType.UI1);
        }
    }

    [Fact]
    public void Non_empty_byte_array_and_null_safearray_pointer_behave_identically_with_opt_in()
    {
        ColumnDescriptor ole = OleColumn();

        nint arr = SafeArrays.Create(VarType.UI1, (0, 2));
        try
        {
            byte* p = (byte*)SafeArrays.ElementPointer(arr, 0);
            p[0] = 0xAA;
            p[1] = 0x55;
            var incoming = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };

            ConversionResult res = AssignmentConversion.Convert(in incoming, ole, 1033u, allowEmptyLongBinary: true);
            Assert.True(res.Succeeded);
            Assert.Equal(NativeKind.LongBinary, res.Value.Kind);
            Assert.Equal(new byte[] { 0xAA, 0x55 }, res.Value.Bytes);
        }
        finally
        {
            using OwnedVariant owned = OwnedVariant.TakeArray(arr, VarType.UI1);
        }

        var nullPtr = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = 0 };
        ConversionResult nullPtrRes = AssignmentConversion.Convert(in nullPtr, ole, 1033u, allowEmptyLongBinary: true);
        Assert.False(nullPtrRes.Succeeded);
        Assert.Equal(MutationOpen.ConversionNotRecorded, nullPtrRes.Open);
    }
}
