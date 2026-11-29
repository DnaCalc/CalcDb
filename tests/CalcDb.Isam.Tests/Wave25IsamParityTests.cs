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

        // evidence/r-q-fmt-sort/len-series-sharp-s-accdb (#138): second AddNew after a 3022 Duplicate refusal resets
        // EditMode back to AddNew and accepts a replacement row on a table without AutoNumber or defaults.
        using (var noAuAfterDup = new ReplayFixture(StrAccdb))
        {
            (TableDefinition sTable, TableEditContext sCtx) = noAuAfterDup.Table("S")!.Value;
            ColumnDescriptor idCol = sTable.Columns.Single(c => c.Name == "ID");
            var ws = new TransactionCoordinator(new LockerId(1))
            {
                Publisher = noAuAfterDup,
                Clock = static () => TimeSpan.Zero,
            };
            using var cursor = (TableCursor)noAuAfterDup.Open(sTable, 1)!;
            var frame = new EditFrame(sCtx, cursor, ws);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(950)).Succeeded);
            Assert.True(frame.Update().Succeeded);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(950)).Succeeded);
            UpdateOutcome dup = frame.Update();
            Assert.False(dup.Succeeded);
            Assert.Equal(MutationError.Duplicate, dup.Error?.Number);
            Assert.True(frame.AddNew().Succeeded);
            Assert.True(frame.Assign(idCol, I4(951)).Succeeded);
            Assert.True(frame.Update().Succeeded);
        }
    }

    [Fact]
    public void NullInIndex_refusal_on_secondary_index_persists_prior_index_DistinctCount()
    {
        // evidence/r-fix-fmt-sort/sort3b-nulls-refusals (#98): when NI8 (PK_NI8 at physical 0, IX DISALLOW NULL at physical 1)
        // refuses an INSERT with 3058 because of Null in IX, PK_NI8's UniqueEntryCount still increments for each unique ID.
        const string nullsRefusalsClosedSha = "917223122e368a882d1f1b254d0f8f8b02dc4fb10870e620939905a8e17a3298";
        using var fx = new ReplayFixture(nullsRefusalsClosedSha);
        (TableDefinition ni8, TableEditContext ni8Ctx) = fx.Table("NI8")!.Value;
        uint beforePkDistinct = ni8.PhysicalIndexes.Single(p => p.Number == 0).UniqueEntryCount;
        Assert.Equal(18u, beforePkDistinct);

        ColumnDescriptor idCol = ni8.Columns.Single(c => c.Name == "ID");
        ColumnDescriptor kCol = ni8.Columns.Single(c => c.Name == "K");
        ColumnDescriptor nCol = ni8.Columns.Single(c => c.Name == "N");
        var ws = new TransactionCoordinator(new LockerId(1))
        {
            Publisher = fx,
            Clock = static () => TimeSpan.Zero,
        };
        using var cursor = (TableCursor)fx.Open(ni8, 1)!;
        var frame = new EditFrame(ni8Ctx, cursor, ws);
        Assert.True(frame.AddNew().Succeeded);
        Assert.True(frame.Assign(idCol, I4(99)).Succeeded);
        Assert.True(frame.Assign(kCol, new NativeVariant { Vt = (ushort)VarType.Null }).Succeeded);
        Assert.True(frame.Assign(nCol, I4(1)).Succeeded);
        UpdateOutcome refused = frame.Update();
        Assert.False(refused.Succeeded);
        Assert.Equal(MutationError.NullInIndex, refused.Error?.Number);

        TableDefSegmentView? seg = TableDefSegmentView.Open(ni8.FirstPage, p => fx.Cache.Pin(p).Pin is { } pin ? CopyPin(pin) : null, FormatDescriptor.Jet4Family, 64, out _);
        Assert.NotNull(seg);
        TableDefinition? ni8After = TableDefDecoder.Decode(seg!, ni8.FirstPage, FormatDescriptor.Jet4Family, out _);
        Assert.NotNull(ni8After);
        Assert.Equal(19u, ni8After!.PhysicalIndexes.Single(p => p.Number == 0).UniqueEntryCount);
    }

    private static ReadOnlyMemory<byte> CopyPin(PagePin pin)
    {
        using (pin)
        {
            return pin.Bytes.ToArray();
        }
    }
}
