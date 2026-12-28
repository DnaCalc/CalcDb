using CalcDb.Isam;
using CalcDb.Sql;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Wave 212 Track 2 SQL 64-bit scaling tests (<c>A-04 §6.5</c>, <c>O6</c>, <c>D-LARGE-6</c>, <c>T-LARGE-05</c>).
/// </summary>
public sealed class Wave212LargeFileSqlTests
{
    [Fact]
    public void T_LARGE_05_SelectCursor_PackJoinedDerivedRow_preserves_64bit_positive_values_at_32GiB_and_64GiB()
    {
        // A-04 §6.5 (T-LARGE-05): previously (int)((dr.Page << 8) | dr.Row) wrapped negative at Page >= 0x0080_0000
        // (32 GiB sign bit) and collided with -1 sentinel at (0x00FF_FFFF, 0xFF).
        Assert.Equal(-1L, SelectCursor.PackJoinedDerivedRow(null));
        Assert.Equal(0L, SelectCursor.PackJoinedDerivedRow(new RowId(0u, 0)));
        Assert.Equal(0x7FFF_FFFFL, SelectCursor.PackJoinedDerivedRow(new RowId(0x007F_FFFFu, 0xFF)));

        long at32G = SelectCursor.PackJoinedDerivedRow(new RowId(0x0080_0000u, 0));
        Assert.Equal(0x8000_0000L, at32G);
        Assert.True(at32G > 0, "32 GiB page 0x0080_0000 must never wrap negative.");

        long at64GMax = SelectCursor.PackJoinedDerivedRow(new RowId(0x00FF_FFFFu, 0xFF));
        Assert.Equal(0xFFFF_FFFFL, at64GMax);
        Assert.True(at64GMax > 0 && at64GMax != -1L, "(0x00FF_FFFF, 0xFF) must never collide with -1L sentinel.");
    }

    [Fact]
    public void O6_ActionExecutor_RowIdChunkedList_stores_multi_chunk_RowIds_across_64GiB_range()
    {
        // A-04 §6.5 (O6, P17): RowIdChunkedList stores candidates in fixed 16,384-entry chunks (128 KiB/chunk),
        // avoiding contiguous array doubling and the CLR 2 GiB single-array ceiling.
        var list = new ActionExecutor.RowIdChunkedList();
        const int count = ActionExecutor.RowIdChunkedList.ChunkSize * 2 + 123;
        for (int i = 0; i < count; i++)
        {
            uint page = i switch
            {
                0 => 0x0080_0000u,
                count - 1 => 0x00FF_FFFFu,
                _ => (uint)(42 + i),
            };
            list.Add(new RowId(page, (byte)(i & 0xFF)));
        }

        Assert.Equal(count, list.Count);
        Assert.Equal(3, list.ChunkCount);
        Assert.Equal(new RowId(0x0080_0000u, 0), list[0]);
        Assert.Equal(new RowId(42u + ActionExecutor.RowIdChunkedList.ChunkSize, 0), list[ActionExecutor.RowIdChunkedList.ChunkSize]);
        Assert.Equal(new RowId(0x00FF_FFFFu, (byte)((count - 1) & 0xFF)), list[count - 1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => list[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => list[count]);
    }
}
