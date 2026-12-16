using CalcDb.Foundation;

namespace CalcDb.Values.Tests;

/// <summary>
/// Wave 107 Track 2 regression tests for <see cref="SafeArrays.Dimensions"/> and
/// <see cref="SafeArrays.ElementPointer"/> <c>cDims</c> validation (BUG-CRB-020; I-13, T-INT-40, FND-ARRAY).
/// </summary>
public sealed unsafe class Wave107SafeArraysTests
{
    [Fact]
    public void SafeArrays_ElementPointer_validates_cDims_and_null_pointer_before_SafeArrayPtrOfIndex()
    {
        Assert.Throws<ArgumentException>(() => SafeArrays.Dimensions(0));
        Assert.Throws<ArgumentException>(() => SafeArrays.ElementPointer(0, 0));

        // 1-D byte array with non-zero lower bound
        nint psa1 = SafeArrays.Create(VarType.UI1, (5, 3));
        try
        {
            Assert.Equal(1u, SafeArrays.Dimensions(psa1));
            *(byte*)SafeArrays.ElementPointer(psa1, 5) = 0xAA;
            *(byte*)SafeArrays.ElementPointer(psa1, 7) = 0xCC;
            Assert.Equal(0xAA, *(byte*)SafeArrays.ElementPointer(psa1, 5));
            Assert.Equal(0xCC, *(byte*)SafeArrays.ElementPointer(psa1, 7));

            Assert.Throws<ArgumentException>(() => SafeArrays.ElementPointer(psa1));
            Assert.Throws<ArgumentException>(() => SafeArrays.ElementPointer(psa1, 5, 0));
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(psa1));
        }

        // 2-D byte array: passing 1 index must throw ArgumentException instead of stack over-read in SafeArrayPtrOfIndex
        nint psa2 = SafeArrays.Create(VarType.UI1, (0, 2), (0, 3));
        try
        {
            Assert.Equal(2u, SafeArrays.Dimensions(psa2));
            *(byte*)SafeArrays.ElementPointer(psa2, 1, 2) = 0x5A;
            Assert.Equal(0x5A, *(byte*)SafeArrays.ElementPointer(psa2, 1, 2));

            Assert.Throws<ArgumentException>(() => SafeArrays.ElementPointer(psa2));
            Assert.Throws<ArgumentException>(() => SafeArrays.ElementPointer(psa2, 0));
            Assert.Throws<ArgumentException>(() => SafeArrays.ElementPointer(psa2, 0, 0, 0));
        }
        finally
        {
            Assert.Equal(OleAut.S_OK, OleAut.SafeArrayDestroy(psa2));
        }
    }
}
