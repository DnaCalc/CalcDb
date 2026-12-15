using System.Runtime.InteropServices;

using CalcDb.Catalog;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 32 unit tests for <c>r-q57-ready-gate</c> &amp; <c>Decimal(38,0)</c> conversion parity:
/// 1) SQL INSERT into <c>Decimal(38, 0)</c> truncates fractional scale toward zero
///    (<c>evidence/r-str-ado-act/create-ado2-accdb</c>, <c>r-str-ado-act/create-ado3-accdb</c>,
///     <c>r-str-ado-act/create-ado4-accdb</c>, <c>r-ado-1b/create-main</c>, <c>r-ado-1b/create-mdb</c>,
///     <c>r-cursor-1b/create-bulk</c>).
/// 2) Non-<c>(38, 0)</c> Decimal columns keep rejecting extra fractional digits on non-DAO routes.
/// </summary>
public sealed class Wave32IsamAndCatTests
{
    private static ColumnDescriptor NumericCol(byte precision, byte scale) => new()
    {
        Name = "N",
        TypeCode = NativeTypes.Numeric,
        PhysicalNumber = 0,
        VariableIndex = 0,
        ColumnId = 0,
        TypeInfo = (uint)(precision | (scale << 8)),
        Flags = 0x03,
        ExtendedFlags = 0,
        FixedOffset = 0,
        Length = 17,
        IsFixed = true,
        NumericPrecision = precision,
        NumericScale = scale,
    };

    private static NativeVariant DecimalVariant(decimal value) =>
        OwnedVariant.DecimalCell(DecimalValue.FromDecimal(value));

    [Fact]
    public void SqlInsert_into_Decimal_38_0_truncates_fraction_toward_zero()
    {
        // evidence/r-ado-1b/create-main, r-ado-1b/create-mdb (3.125 -> 3, -0.0001 -> -0);
        // evidence/r-cursor-1b/create-bulk (1.5 -> 1); r-str-ado-act/create-ado2-accdb,
        // r-str-ado-act/create-ado3-accdb, r-str-ado-act/create-ado4-accdb.
        ColumnDescriptor dec38 = NumericCol(38, 0);

        ConversionResult c1 = AssignmentConversion.Convert(DecimalVariant(3.125m), dec38, 1033, dt2Mode: ExtendedDateTimeWriteMode.SqlInsert);
        Assert.True(c1.Succeeded);
        Assert.Equal(NativeKind.Decimal, c1.Value.Kind);
        Assert.Equal((UInt128)3, c1.Value.Decimal.Magnitude);
        Assert.False(c1.Value.Decimal.Negative);
        Assert.Equal((byte)0, c1.Value.Decimal.Scale);

        ConversionResult c2 = AssignmentConversion.Convert(DecimalVariant(-0.0001m), dec38, 1033, dt2Mode: ExtendedDateTimeWriteMode.SqlInsert);
        Assert.True(c2.Succeeded);
        Assert.Equal(UInt128.Zero, c2.Value.Decimal.Magnitude);
        Assert.True(c2.Value.Decimal.Negative);

        ConversionResult c3 = AssignmentConversion.Convert(DecimalVariant(1.5m), dec38, 1033, dt2Mode: ExtendedDateTimeWriteMode.SqlInsert);
        Assert.True(c3.Succeeded);
        Assert.Equal((UInt128)1, c3.Value.Decimal.Magnitude);

        ConversionResult c4 = AssignmentConversion.Convert(DecimalVariant(-2.9m), dec38, 1033, dt2Mode: ExtendedDateTimeWriteMode.SqlInsert);
        Assert.True(c4.Succeeded);
        Assert.Equal((UInt128)2, c4.Value.Decimal.Magnitude);
        Assert.True(c4.Value.Decimal.Negative);

        ConversionResult c5 = AssignmentConversion.Convert(DecimalVariant(42m), dec38, 1033, dt2Mode: ExtendedDateTimeWriteMode.SqlInsert);
        Assert.True(c5.Succeeded);
        Assert.Equal((UInt128)42, c5.Value.Decimal.Magnitude);

        // Non-(38, 0) Numeric column without allowDaoConversions still refuses extra fractional scale.
        ColumnDescriptor dec18_4 = NumericCol(18, 4);
        ConversionResult nonDraft = AssignmentConversion.Convert(DecimalVariant(1.12345m), dec18_4, 1033, dt2Mode: ExtendedDateTimeWriteMode.SqlInsert, allowDaoConversions: false);
        Assert.False(nonDraft.Succeeded);
        Assert.Equal(MutationOpen.ConversionNotRecorded, nonDraft.Open);

        // Numeric(38, 0) on non-SQL-INSERT route (e.g. DaoTable) without allowDaoConversions still retains ColumnType refusal.
        ConversionResult nonSql = AssignmentConversion.Convert(DecimalVariant(3.125m), dec38, 1033, dt2Mode: ExtendedDateTimeWriteMode.DaoTable, allowDaoConversions: false);
        Assert.False(nonSql.Succeeded);
        Assert.Equal(MutationOpen.ColumnType, nonSql.Open);
    }

    private static unsafe ConversionResult ConvertOwned(OwnedVariant variant, ColumnDescriptor column) =>
        AssignmentConversion.Convert(*variant.Pointer, column, 1033, allowDaoConversions: true, dt2Mode: ExtendedDateTimeWriteMode.DaoTable);

    [Fact]
    public void DaoPut_into_Decimal_38_0_accepts_integers_and_fails_3759_on_fraction()
    {
        // evidence/r-sort-3/create-nums-accdb & create-nums-mdb (#380..#416):
        // NU.X (DAO CreateField dbDecimal => Decimal(38, 0)) accepts "-1", "0", "1", VT_I4 7 and fails 3759 on fractional values.
        ColumnDescriptor dec38 = NumericCol(38, 0);

        using (OwnedVariant v = OwnedVariant.FromText("-1"))
        {
            ConversionResult negOne = ConvertOwned(v, dec38);
            Assert.True(negOne.Succeeded);
            Assert.Equal((UInt128)1, negOne.Value.Decimal.Magnitude);
            Assert.True(negOne.Value.Decimal.Negative);
        }

        using (OwnedVariant v = OwnedVariant.FromText("0"))
        {
            ConversionResult zero = ConvertOwned(v, dec38);
            Assert.True(zero.Succeeded);
            Assert.Equal(UInt128.Zero, zero.Value.Decimal.Magnitude);
            Assert.False(zero.Value.Decimal.Negative);
        }

        using (OwnedVariant v = OwnedVariant.FromText("1"))
        {
            ConversionResult one = ConvertOwned(v, dec38);
            Assert.True(one.Succeeded);
            Assert.Equal((UInt128)1, one.Value.Decimal.Magnitude);
            Assert.False(one.Value.Decimal.Negative);
        }

        using (OwnedVariant v = OwnedVariant.FromInt32(7))
        {
            ConversionResult i4 = ConvertOwned(v, dec38);
            Assert.True(i4.Succeeded);
            Assert.Equal((UInt128)7, i4.Value.Decimal.Magnitude);
            Assert.False(i4.Value.Decimal.Negative);
        }

        foreach (string fracText in new[] { "-12345678901234.5678", "-0.0001", "0.0001", "1.5", "12345678901234.5678" })
        {
            using OwnedVariant v = OwnedVariant.FromText(fracText);
            ConversionResult frac = ConvertOwned(v, dec38);
            Assert.False(frac.Succeeded);
            Assert.Equal(MutationError.DecimalScaleTruncation, frac.Error?.Number);
        }

        using (OwnedVariant v = OwnedVariant.FromCurrency(15_000L))
        {
            ConversionResult cyFrac = ConvertOwned(v, dec38);
            Assert.False(cyFrac.Succeeded);
            Assert.Equal(MutationError.DecimalScaleTruncation, cyFrac.Error?.Number);
        }
    }

    [Fact]
    public void SqlUpdate_whole_decimal_into_Decimal_38_0_succeeds_while_fraction_and_non_decimal_refuse()
    {
        // evidence/r-q32-dao-select-lv/create-accdb, create-mdb (calls 64-65):
        // UPDATE T SET FDec = 7 / 12345 into DAO-created Decimal(38, 0) passes whole-number VT_DECIMAL with SqlUpdateOrDynaset.
        ColumnDescriptor dec38 = NumericCol(38, 0);

        ConversionResult whole7 = AssignmentConversion.Convert(DecimalVariant(7m), dec38, 1033, allowDaoConversions: false, dt2Mode: ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowSqlUpdateDraftDecimal38: true);
        Assert.True(whole7.Succeeded);
        Assert.Equal((UInt128)7, whole7.Value.Decimal.Magnitude);
        Assert.Equal((byte)0, whole7.Value.Decimal.Scale);
        Assert.False(whole7.Value.Decimal.Negative);

        ConversionResult whole12345 = AssignmentConversion.Convert(DecimalVariant(12345m), dec38, 1033, allowDaoConversions: false, dt2Mode: ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowSqlUpdateDraftDecimal38: true);
        Assert.True(whole12345.Succeeded);
        Assert.Equal((UInt128)12345, whole12345.Value.Decimal.Magnitude);

        // Trailing zero decimal scale normalizes cleanly to whole number.
        ConversionResult trailingZero = AssignmentConversion.Convert(DecimalVariant(7.00m), dec38, 1033, allowDaoConversions: false, dt2Mode: ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowSqlUpdateDraftDecimal38: true);
        Assert.True(trailingZero.Succeeded);
        Assert.Equal((UInt128)7, trailingZero.Value.Decimal.Magnitude);

        // Refused neighbour (H3): DAO SELECT dynaset put (allowSqlUpdateDraftDecimal38: false) stays ColumnType.
        ConversionResult dynasetPut = AssignmentConversion.Convert(DecimalVariant(7m), dec38, 1033, allowDaoConversions: false, dt2Mode: ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowSqlUpdateDraftDecimal38: false);
        Assert.False(dynasetPut.Succeeded);
        Assert.Equal(MutationOpen.ColumnType, dynasetPut.Open);

        // Refused neighbour: non-zero fractional VT_DECIMAL on SqlUpdateOrDynaset refuses ConversionNotRecorded (not truncated).
        ConversionResult frac = AssignmentConversion.Convert(DecimalVariant(7.5m), dec38, 1033, allowDaoConversions: false, dt2Mode: ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowSqlUpdateDraftDecimal38: true);
        Assert.False(frac.Succeeded);
        Assert.Equal(MutationOpen.ConversionNotRecorded, frac.Open);

        // Refused neighbour: non-VT_DECIMAL incoming (e.g. VT_I4 / VT_BSTR) on SqlUpdateOrDynaset without allowDaoConversions stays ColumnType.
        using OwnedVariant i4 = OwnedVariant.FromInt32(7);
        unsafe
        {
            ConversionResult nonDec = AssignmentConversion.Convert(*i4.Pointer, dec38, 1033, allowDaoConversions: false, dt2Mode: ExtendedDateTimeWriteMode.SqlUpdateOrDynaset, allowSqlUpdateDraftDecimal38: true);
            Assert.False(nonDec.Succeeded);
            Assert.Equal(MutationOpen.ColumnType, nonDec.Open);
        }
    }
}
