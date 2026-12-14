using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 83 Track 1 DAO <c>Field.Value</c> variant-tag conversion tests (<c>r-wire</c> put-tags records, W-05/R-WIRE-1):
/// <list type="bullet">
///   <item>put-tags-boolean, put-tags-byte, put-tags-integer, put-tags-long, put-tags-single, put-tags-double, put-tags-currency, put-tags-date, put-tags-decimal, put-tags-text, put-tags-memo call #66: <c>VT_ARRAY|VT_UI1 [0+1] 07</c> fails ACE 3421 (<c>MutationError.Conversion</c>).</item>
///   <item>put-tags-binary and put-tags-ole call #10 (<c>VT_EMPTY</c> -&gt; Null), #22..#50 (non-BSTR/non-array scalars -&gt; 3421), and #62 (<c>VT_BSTR ""</c> -&gt; Null).</item>
///   <item>put-tags-text and put-tags-memo calls #26 (<c>VT_UI1</c>), #30 (<c>VT_I2</c>), #38 (<c>VT_R4</c>) format to text under session LCID.</item>
///   <item>put-tags-byte call #22 (<c>VT_BOOL -1</c> -&gt; 3421).</item>
/// </list>
/// </summary>
public sealed unsafe class Wave83AssignmentConversionTests
{
    private static ColumnDescriptor Col(string name, byte typeCode, int length = 4, bool isFixed = true, byte precision = 0, byte scale = 0) => new()
    {
        Name = name,
        TypeCode = typeCode,
        PhysicalNumber = 0,
        VariableIndex = 0,
        ColumnId = 0,
        TypeInfo = (ushort)(precision | (scale << 8)),
        Flags = (byte)(isFixed ? 1 : 0),
        ExtendedFlags = 0,
        FixedOffset = 0,
        Length = length,
        IsFixed = isFixed,
    };

    [Theory]
    [InlineData(NativeTypes.Boolean, 1)]
    [InlineData(NativeTypes.Byte, 1)]
    [InlineData(NativeTypes.Integer, 2)]
    [InlineData(NativeTypes.Long, 4)]
    [InlineData(NativeTypes.Single, 4)]
    [InlineData(NativeTypes.Double, 8)]
    [InlineData(NativeTypes.Currency, 8)]
    [InlineData(NativeTypes.DateTime, 8)]
    [InlineData(NativeTypes.Numeric, 17)]
    [InlineData(NativeTypes.Text, 510)]
    [InlineData(NativeTypes.Memo, 0)]
    public void ByteArray_put_into_nonBinary_dao_column_fails_3421_matching_put_tags_call_66(byte typeCode, int length)
    {
        // r-wire/put-tags-boolean, r-wire/put-tags-byte, r-wire/put-tags-integer, r-wire/put-tags-long,
        // r-wire/put-tags-single, r-wire/put-tags-double, r-wire/put-tags-currency, r-wire/put-tags-date,
        // r-wire/put-tags-decimal, r-wire/put-tags-text, r-wire/put-tags-memo call #66.
        ColumnDescriptor col = typeCode == NativeTypes.Numeric
            ? Col("F", typeCode, length, isFixed: true, precision: 38, scale: 0)
            : Col("F", typeCode, length, isFixed: typeCode is not (NativeTypes.Text or NativeTypes.Memo));
        nint arr = SafeArrays.Create(VarType.UI1, (0, 1));
        try
        {
            *(byte*)SafeArrays.ElementPointer(arr, 0) = 0x07;
            var incoming = new NativeVariant { Vt = (ushort)(VarType.Array | VarType.UI1), Pointer = arr };

            ConversionResult res = AssignmentConversion.Convert(in incoming, col, 1033u, allowDaoConversions: true);
            Assert.False(res.Succeeded);
            Assert.Equal(MutationError.Conversion, res.Error?.Number);
            Assert.Equal(MutationErrorSource.Field, res.Error?.Source);
        }
        finally
        {
            using OwnedVariant owned = OwnedVariant.TakeArray(arr, VarType.UI1);
        }
    }

    [Fact]
    public void Binary_and_Ole_dao_puts_accept_Empty_and_empty_Bstr_as_Null_and_reject_scalars_3421()
    {
        // r-wire/put-tags-binary (0ab4931df9.a1 #10, #22..#50, #62) and r-wire/put-tags-ole (83f150819a.a1 #10, #22..#50, #62).
        ColumnDescriptor binCol = Col("FBin", NativeTypes.Binary, 255, isFixed: true);
        ColumnDescriptor oleCol = Col("FOle", NativeTypes.Ole, 0, isFixed: false);

        var emptyVar = new NativeVariant { Vt = (ushort)VarType.Empty };
        using OwnedVariant emptyBstr = OwnedVariant.FromText("");

        foreach (ColumnDescriptor col in new[] { binCol, oleCol })
        {
            ConversionResult emptyRes = AssignmentConversion.Convert(in emptyVar, col, 1033u, allowEmptyBstrBinaryNull: true, allowDaoConversions: true);
            Assert.True(emptyRes.Succeeded);
            Assert.Equal(NativeKind.Null, emptyRes.Value.Kind);

            ConversionResult bstrRes = AssignmentConversion.Convert(in *emptyBstr.Pointer, col, 1033u, allowEmptyBstrBinaryNull: true, allowDaoConversions: true);
            Assert.True(bstrRes.Succeeded);
            Assert.Equal(NativeKind.Null, bstrRes.Value.Kind);

            // Without allowEmptyBstrBinaryNull (e.g. DefaultValue = ""), empty BSTR stays ColumnType on both Binary and Ole.
            ConversionResult bstrNoFlag = AssignmentConversion.Convert(in *emptyBstr.Pointer, col, 1033u, allowEmptyBstrBinaryNull: false, allowDaoConversions: true);
            Assert.False(bstrNoFlag.Succeeded);
            Assert.Equal(MutationOpen.ColumnType, bstrNoFlag.Open);

            NativeVariant[] scalars =
            [
                new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = -1 },
                new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 7 },
                new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 7 },
                new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 7 },
                new NativeVariant { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(1.5f) },
                new NativeVariant { Vt = (ushort)VarType.R8, Double = 1.5 },
                new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = 15000 },
                new NativeVariant { Vt = (ushort)VarType.Date, Double = 1.5 },
            ];
            foreach (NativeVariant s in scalars)
            {
                ConversionResult scalarRes = AssignmentConversion.Convert(in s, col, 1033u, allowEmptyBstrBinaryNull: true, allowDaoConversions: true);
                Assert.False(scalarRes.Succeeded);
                Assert.Equal(MutationError.Conversion, scalarRes.Error?.Number);
                Assert.Equal(MutationErrorSource.Field, scalarRes.Error?.Source);
            }
        }
    }

    [Fact]
    public void Text_and_Memo_dao_puts_format_UI1_I2_R4_matching_put_tags_text_and_memo()
    {
        // r-wire/put-tags-text (662c462ba7.a1 #26, #30, #38) and r-wire/put-tags-memo (dfd771dd2c.a1 #26, #30, #38).
        ColumnDescriptor textCol = Col("FText", NativeTypes.Text, 510, isFixed: false);
        ColumnDescriptor memoCol = Col("FMemo", NativeTypes.Memo, 0, isFixed: false);

        var ui1 = new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 7 };
        var i2 = new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 7 };
        var r4 = new NativeVariant { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(1.5f) };

        foreach (ColumnDescriptor col in new[] { textCol, memoCol })
        {
            ConversionResult r1 = AssignmentConversion.Convert(in ui1, col, 1033u, allowDaoConversions: true);
            Assert.True(r1.Succeeded);
            Assert.Equal("7", r1.Value.Text);

            ConversionResult r2 = AssignmentConversion.Convert(in i2, col, 1033u, allowDaoConversions: true);
            Assert.True(r2.Succeeded);
            Assert.Equal("7", r2.Value.Text);

            ConversionResult r3 = AssignmentConversion.Convert(in r4, col, 1033u, allowDaoConversions: true);
            Assert.True(r3.Succeeded);
            Assert.Equal("1.5", r3.Value.Text);
        }
    }

    [Fact]
    public void Byte_dao_put_rejects_VT_BOOL_minus1_with_3421_matching_put_tags_byte_call_22()
    {
        // r-wire/put-tags-byte (c693ce478a.a1 #22).
        ColumnDescriptor byteCol = Col("FByte", NativeTypes.Byte, 1, isFixed: true);
        var vtTrue = new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = -1 };

        ConversionResult res = AssignmentConversion.Convert(in vtTrue, byteCol, 1033u, allowDaoConversions: true);
        Assert.False(res.Succeeded);
        Assert.Equal(MutationError.Conversion, res.Error?.Number);
        Assert.Equal(MutationErrorSource.Field, res.Error?.Source);
    }
}
