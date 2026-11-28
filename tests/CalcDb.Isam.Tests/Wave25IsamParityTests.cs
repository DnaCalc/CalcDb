using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Tests.Edit;
using CalcDb.Isam.Transactions;
using CalcDb.Storage;
using CalcDb.Values;

namespace CalcDb.Isam.Tests;

/// <summary>
/// Wave 25 ISAM parity tests:
/// 1) <see cref="AssignmentConversion"/> over-length <c>VT_ARRAY|VT_UI1</c> into <c>BINARY(n)</c> returns 3163
///    <see cref="MutationError.FieldTooSmall"/> (<c>evidence/r-q-fmt-sort/binary-bytes-accdb</c> #82,
///    <c>evidence/r-fix-wire-ado/ado-write-values-text-binary</c> #948), while <c>LONGBINARY</c> accepts 256+ bytes.
/// 2) Repeated <see cref="EditFrame.AddNew"/> without pending <see cref="EditFrame.Update"/> succeeds on tables
///    without AutoNumber or column defaults (<c>evidence/r-q-fmt-sort/len-series-a-accdb</c> #138) and stays
///    refused with <see cref="MutationOpen.RepeatedAddNew"/> when AutoNumber or defaults exist.
/// </summary>
public sealed class Wave25IsamParityTests
{
    private const string StrAccdb = "22b81465269ae9b0dd729590d416c3778eb3385aaa2721a160665537a2cbc5a7"; // S without AutoNumber or defaults
    private const string EditAutoFixture = "71c42e613e63fe3e63f039644361c9de802a35d12605ec28ea0daa75f697f72b"; // G with AutoNumber

    private static ColumnDescriptor Col(string name, byte typeCode, int length) => new()
    {
        Name = name,
        TypeCode = typeCode,
        PhysicalNumber = 0,
        VariableIndex = 0,
        ColumnId = 0,
        TypeInfo = 0,
        Flags = 0,
        ExtendedFlags = 0,
        FixedOffset = 0,
        Length = length,
        IsFixed = false,
    };

    private static NativeVariant I4(int v) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)v };

    private static unsafe void WithByteArray(int length, Action<NativeVariant> use)
    {
        using OwnedVariant arr = OwnedVariant.TakeArray(SafeArrays.Create(VarType.UI1, (0, length)), VarType.UI1);
        byte[] src = new byte[length];
        for (int i = 0; i < src.Length; i++)
        {
            src[i] = (byte)(i & 0xFF);
        }
        src.AsSpan().CopyTo(new Span<byte>(SafeArrays.ElementPointer(arr.Pointer->Pointer, 0), length));
        use(*arr.Pointer);
    }

    [Fact]
    public void Binary_assignment_exceeding_column_length_returns_3163_FieldTooSmall()
    {
        // evidence/r-q-fmt-sort/binary-bytes-accdb #82 (256-byte array -> BINARY(255) = 3163),
        // evidence/r-fix-wire-ado/ado-write-values-text-binary #948.
        ColumnDescriptor bin255 = Col("FB", NativeTypes.Binary, 255);
        ColumnDescriptor longBin = Col("FLB", NativeTypes.Ole, 0);

        WithByteArray(255, v =>
        {
            ConversionResult ok = AssignmentConversion.Convert(v, bin255, 7177);
            Assert.True(ok.Succeeded);
            Assert.Equal(255, ok.Value.Bytes!.Length);
        });

        WithByteArray(256, v =>
        {
            ConversionResult tooBig = AssignmentConversion.Convert(v, bin255, 7177);
            Assert.False(tooBig.Succeeded);
            Assert.NotNull(tooBig.Error);
            Assert.Equal(MutationError.FieldTooSmall, tooBig.Error.Value.Number);
            Assert.Equal(MutationErrorSource.Field, tooBig.Error.Value.Source);

            ConversionResult oleOk = AssignmentConversion.Convert(v, longBin, 7177);
            Assert.True(oleOk.Succeeded);
            Assert.Equal(256, oleOk.Value.Bytes!.Length);
        });
    }

    [Fact]
    public void Repeated_AddNew_succeeds_without_autonumber_or_defaults_and_refuses_with_autonumber()
    {
        // evidence/r-q-fmt-sort/len-series-a-accdb (#138): second AddNew resets the staging buffer on non-autonumber/non-default tables.
        using (var noAu = new ReplayFixture(StrAccdb))
        {
            (TableDefinition sTable, TableEditContext sCtx) = noAu.Table("S")!.Value;
            ColumnDescriptor idCol = sTable.Columns.Single(c => c.Name == "ID");
            var ws = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = noAu,
                Clock = static () => TimeSpan.Zero,
            };
            using var cursor = (TableCursor)noAu.Open(sTable, 1)!;
            var frame = new EditFrame(sCtx, cursor, ws);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(900)).Succeeded);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(901)).Succeeded);
            Assert.True(frame.Update().Succeeded);
        }

        // Tables with an AutoNumber or column default remain cleanly refused (MutationOpen.RepeatedAddNew).
        using (var withAu = new ReplayFixture(EditAutoFixture))
        {
            (TableDefinition auTable, TableEditContext auCtx) = withAu.Table("G")!.Value;
            Assert.NotNull(auCtx.Semantics.AutoNumber);
            var ws = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = withAu,
                Clock = static () => TimeSpan.Zero,
            };
            using var cursor = (TableCursor)withAu.Open(auTable, 1)!;
            var frame = new EditFrame(auCtx, cursor, ws);
            Assert.True(frame.AddNew().Succeeded);
            var second = frame.AddNew();
            Assert.False(second.Succeeded);
            Assert.Equal(MutationOpen.RepeatedAddNew, second.Open);
        }
    }
}
