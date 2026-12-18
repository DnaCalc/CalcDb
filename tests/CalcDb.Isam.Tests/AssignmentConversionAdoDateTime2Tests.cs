using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Unit tests for ACE OLE DB's 42-byte raw <c>DBTIMESTAMP</c> encoding of <c>VT_DATE</c> puts into
/// <see cref="NativeTypes.ExtendedDateTime"/> columns (<c>R-FMT-2</c>, <c>R-ADO-1</c>,
/// <c>evidence/r-q49-dt2-draftprops/dt2-ado-addnew-edit-accdb</c> <c>312634245f.a2</c> p46 row ID=3, p47 row ID=13).
/// </summary>
public sealed class AssignmentConversionAdoDateTime2Tests
{
    private static readonly ColumnDescriptor DateTime2Column = new()
    {
        Name = "D",
        TypeCode = NativeTypes.ExtendedDateTime,
        PhysicalNumber = 1,
        VariableIndex = 0,
        ColumnId = 1,
        TypeInfo = 0,
        Flags = 0x01,
        ExtendedFlags = 0,
        FixedOffset = 4,
        Length = 42,
        IsFixed = true,
        Ordinal = 1,
    };

    [Fact]
    public void AdoOleDbDateTime2Timestamp_Encodes2026Date_MatchesAcePage46Bytes()
    {
        double oaDate = BitConverter.Int64BitsToDouble(0x40e680d2556d9b1eL); // 2026-03-05 13:45:01
        NativeVariant incoming = new() { Vt = (ushort)VarType.Date, Double = oaDate };

        ConversionResult result = AssignmentConversion.Convert(
            in incoming,
            DateTime2Column,
            lcid: 1033,
            adoOleDbDateTime2Timestamp: true);

        Assert.True(result.Succeeded);
        Assert.Equal(NativeKind.ExtendedDateTime, result.Value.Kind);
        byte[] expected = new byte[42];
        byte[] prefix = [0xEA, 0x07, 0x03, 0x00, 0x05, 0x00, 0x0D, 0x00, 0x2D, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00];
        prefix.CopyTo(expected, 0);
        Assert.Equal(expected, result.Value.Bytes);
        Assert.False(ExtendedDateTimeCodec.TryDecode(result.Value.Bytes!, out _));
    }

    [Fact]
    public void AdoOleDbDateTime2Timestamp_EncodesZeroDate_MatchesAcePage47Bytes()
    {
        NativeVariant incoming = new() { Vt = (ushort)VarType.Date, Double = 0.0 }; // 1899-12-30 00:00:00

        ConversionResult result = AssignmentConversion.Convert(
            in incoming,
            DateTime2Column,
            lcid: 1033,
            adoOleDbDateTime2Timestamp: true);

        Assert.True(result.Succeeded);
        Assert.Equal(NativeKind.ExtendedDateTime, result.Value.Kind);
        byte[] expected = new byte[42];
        byte[] prefix = [0x6B, 0x07, 0x0C, 0x00, 0x1E, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        prefix.CopyTo(expected, 0);
        Assert.Equal(expected, result.Value.Bytes);
        Assert.False(ExtendedDateTimeCodec.TryDecode(result.Value.Bytes!, out _));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-700_000.0)]
    [InlineData(3_000_000.0)]
    public void AdoOleDbDateTime2Timestamp_RejectsOutOfRangeOrNonFiniteOleDate(double badDate)
    {
        NativeVariant incoming = new() { Vt = (ushort)VarType.Date, Double = badDate };

        ConversionResult result = AssignmentConversion.Convert(
            in incoming,
            DateTime2Column,
            lcid: 1033,
            adoOleDbDateTime2Timestamp: true);

        Assert.False(result.Succeeded);
        Assert.Equal(MutationError.ExtendedDateTimeInvalid, result.Error?.Number);
    }

    [Fact]
    public void DefaultMode_StillEncodesDaoAsciiDateTime2Layout()
    {
        NativeVariant incoming = new() { Vt = (ushort)VarType.Date, Double = 0.0 };

        ConversionResult result = AssignmentConversion.Convert(
            in incoming,
            DateTime2Column,
            lcid: 1033,
            dt2Mode: ExtendedDateTimeWriteMode.DaoTable);

        Assert.True(result.Succeeded);
        Assert.Equal(NativeKind.ExtendedDateTime, result.Value.Kind);
        Assert.True(ExtendedDateTimeCodec.TryDecode(result.Value.Bytes!, out ExtendedDateTimeValue decoded));
        Assert.Equal("12/30/1899 00:00:00.0000000", decoded.FormatDao());
    }
}
