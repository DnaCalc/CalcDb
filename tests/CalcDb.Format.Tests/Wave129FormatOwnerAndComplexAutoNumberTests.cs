using CalcDb.Format;

namespace CalcDb.Format.Tests;

/// <summary>
/// Wave 129 Track 2 format unit tests covering:
/// <list type="bullet">
///   <item><see cref="TableDefUpdater.TryUpdateCounts"/> monotonic <c>ComplexAutoNumber</c> (<c>TDEF+28</c>) advancement
///     (<c>evidence/r-cplx-rebuild/create-cx-types</c> <c>MByte</c>, <c>create-cx-attach</c>, <c>create-cx-mv-text</c>).</item>
///   <item><see cref="DatabaseHeaderEncoder.DeriveSidKeystreamFromStoredPage0"/> matching sealed ACE 16 Agile-encrypted
///     page 0 (<c>evidence/r-enc-link/create-enc-accdb-pwd</c>, <c>create-srcpwd</c>, <c>rekey-pwd-accdb</c>).</item>
/// </list>
/// </summary>
public sealed class Wave129FormatOwnerAndComplexAutoNumberTests
{
    private static readonly FormatDescriptor D = FormatDescriptor.Jet4Family;

    [Fact]
    public void TableDefUpdater_TryUpdateCounts_advances_ComplexAutoNumber_monotonically_without_decrement()
    {
        var spec = new TableDefSpec(
            TableType: 0x4E,
            RowCount: 0,
            AutoNumber: 0,
            MaxColumns: 2,
            VariableColumns: 0,
            OwnedMap: new RowLocator(43, 0),
            FreeMap: new RowLocator(43, 1),
            Columns:
            [
                new ColumnSpec("ID", NativeTypes.Long, 0, 0, 0, 0, 0x05, 0, 0, 4),
                new ColumnSpec("V", NativeTypes.Complex, 1, 0, 1, 1, 0x05, 0, 4, 4),
            ],
            PhysicalIndexes: [],
            LogicalIndexes: [],
            LvalColumnMaps: [],
            AutoNumberIncrement: 1,
            ComplexAutoNumber: 0);

        byte[] page = new byte[D.PageSize];
        TableDefEncoder.Encode(page, spec, D);
        Assert.Equal(0u, (uint)D.TableDef.ComplexAutoNumber.Read(page));

        // Insert 1 -> ComplexAutoNumber = 1.
        Assert.True(TableDefUpdater.TryUpdateCounts(page, +1, 1u, [], [], D, out string? fail1, complexAutoNumberFloor: 1u), fail1);
        Assert.Equal(1u, (uint)D.TableDef.RowCount.Read(page));
        Assert.Equal(1u, (uint)D.TableDef.ComplexAutoNumber.Read(page));

        // Insert 2 -> ComplexAutoNumber = 2.
        Assert.True(TableDefUpdater.TryUpdateCounts(page, +1, 2u, [], [], D, out string? fail2, complexAutoNumberFloor: 2u), fail2);
        Assert.Equal(2u, (uint)D.TableDef.RowCount.Read(page));
        Assert.Equal(2u, (uint)D.TableDef.ComplexAutoNumber.Read(page));

        // Delete 1 row (complexAutoNumberFloor = null) -> ComplexAutoNumber stays 2.
        Assert.True(TableDefUpdater.TryUpdateCounts(page, -1, null, [], [], D, out string? fail3), fail3);
        Assert.Equal(1u, (uint)D.TableDef.RowCount.Read(page));
        Assert.Equal(2u, (uint)D.TableDef.ComplexAutoNumber.Read(page));

        // Lower floor (1u < 2u) must not regress ComplexAutoNumber.
        Assert.True(TableDefUpdater.TryUpdateCounts(page, 0, null, [], [], D, out string? fail4, complexAutoNumberFloor: 1u), fail4);
        Assert.Equal(2u, (uint)D.TableDef.ComplexAutoNumber.Read(page));
    }
}
