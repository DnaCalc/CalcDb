using System.Buffers.Binary;
using System.Runtime.InteropServices;
using CalcDb.Catalog;
using CalcDb.Catalog.Browser;
using CalcDb.Evidence;
using CalcDb.Expressions;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Isam.Edit;
using CalcDb.Isam.Portable;
using CalcDb.Isam.Transactions;
using CalcDb.Sql.Browser;
using CalcDb.Sql.LinkedSource;
using CalcDb.Sql.Spill;
using CalcDb.Storage;
using CalcDb.Storage.Browser;
using CalcDb.Values;
using CalcDb.Values.Portable;

namespace CalcDb.Sql.Tests;

/// <summary>
/// Unmanaged fake COM <c>IUnknown</c> vtable object for deterministic <c>AddRef</c>/<c>Release</c> refcount tracking
/// in <see cref="TempRecordCodec"/>, <see cref="SpillableAggregateStore"/>, and <see cref="SelectValues"/> tests
/// (I-02, D-VALUE-1, K-VALUE, T-SQL-55, BUG-CRB-015).
/// </summary>
internal sealed unsafe class FakeComUnknown : IDisposable
{
    private nint* _vtable;
    private long* _instance;

    public FakeComUnknown(int initialRefCount = 1)
    {
        _vtable = (nint*)NativeMemory.AllocZeroed(3, (nuint)sizeof(nint));
        _vtable[0] = (nint)(delegate* unmanaged<nint, nint, nint*, int>)&QueryInterface;
        _vtable[1] = (nint)(delegate* unmanaged<nint, uint>)&AddRef;
        _vtable[2] = (nint)(delegate* unmanaged<nint, uint>)&Release;

        _instance = (long*)NativeMemory.AllocZeroed(4, (nuint)sizeof(long));
        *(nint*)_instance = (nint)_vtable;
        _instance[1] = initialRefCount;
        _instance[2] = 0;
        _instance[3] = 0;
    }

    public nint Pointer => (nint)_instance;

    public int RefCount => _instance is null ? 0 : (int)Volatile.Read(ref _instance[1]);

    public int AddRefCount => _instance is null ? 0 : (int)Volatile.Read(ref _instance[2]);

    public int ReleaseCount => _instance is null ? 0 : (int)Volatile.Read(ref _instance[3]);

    [UnmanagedCallersOnly]
    private static int QueryInterface(nint self, nint riid, nint* ppv)
    {
        if (ppv is not null)
        {
            *ppv = 0;
        }
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    [UnmanagedCallersOnly]
    private static uint AddRef(nint self)
    {
        long* inst = (long*)self;
        Interlocked.Increment(ref inst[2]);
        return (uint)Interlocked.Increment(ref inst[1]);
    }

    [UnmanagedCallersOnly]
    private static uint Release(nint self)
    {
        long* inst = (long*)self;
        Interlocked.Increment(ref inst[3]);
        return (uint)Interlocked.Decrement(ref inst[1]);
    }

    public void Dispose()
    {
        if (_instance is not null)
        {
            NativeMemory.Free(_instance);
            _instance = null;
        }
        if (_vtable is not null)
        {
            NativeMemory.Free(_vtable);
            _vtable = null;
        }
    }
}

/// <summary>
/// Wave 106 Track 1 regression tests covering:
/// Cluster A (<c>BUG-CRB-015</c>: <c>I-02</c>, <c>D-VALUE-1</c>, <c>K-VALUE</c>, <c>II-11 §§10–20</c>, <c>T-SQL-31/35/54/55/59</c>),
/// Cluster B (<c>BUG-CRB-023</c>: <c>II-11</c>, <c>R-SQL-1</c>, <c>R-SQL-2</c>),
/// Cluster C (<c>BUG-CRB-033</c>, <c>BUG-CRB-037</c>: Wave 104 <c>CalcDb.Sql</c> caller wiring).
/// </summary>
public sealed unsafe class Wave106SqlSafetyAndWiringTests
{
    private const string EmptyAccdbSha = "ea467b4c6d6472bc6819b0ddbe535612db76cc9d6bf2bf581d08f149c3765df8";
    private const string CxAttachAccdbSha = "971cacdd54cbb1bad8f9a18b022f5e0949d442fee63430a3165e9ddef5e61485";

    private static DatabaseCollation GeneralCollation => DatabaseCollation.For(new TextSortOrder(1033, 0, 1))!;

    // =================================================================================================================
    // Cluster A — Deliverable 1: TempRecordCodec COM AddRef/Release & partial-encode cleanup (BUG-CRB-015)
    // =================================================================================================================

    [Fact]
    public void TempRecordCodec_com_interface_cells_balance_addref_release_and_unwind_on_partial_failure()
    {
        using var unk = new FakeComUnknown(initialRefCount: 1);
        using var disp = new FakeComUnknown(initialRefCount: 1);

        // 1. Happy path: encode retains 1 ref in owner table; decode retains 1 ref for caller; Clear + Dispose restore refcount 1.
        using (var table = new TempOwnerTable(tableIncarnation: 7, maxEntries: 8))
        {
            var ctx = new TempCodecContext(ownerTable: table);
            var c0 = new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = unk.Pointer };
            var c1 = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = disp.Pointer };
            var cNull = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = 0 };

            Assert.True(TempRecordCodec.TryEncode([c0, c1, cNull], 1, 0, 1, 0, out byte[] frame, out SqlFailure? encFail, ctx), encFail?.ToString());
            Assert.Equal(2, table.ActiveCount);
            Assert.Equal(2, unk.RefCount);
            Assert.Equal(2, disp.RefCount);

            Assert.True(TempRecordCodec.TryDecode(frame, out _, out NativeVariant[] decoded, out _, out SqlFailure? decFail, context: ctx), decFail?.ToString());
            Assert.Equal(3, unk.RefCount);
            Assert.Equal(3, disp.RefCount);
            Assert.Equal(0, decoded[2].Pointer);

            for (int i = 0; i < decoded.Length; i++)
            {
                SelectValues.Clear(ref decoded[i]);
            }
            Assert.Equal(2, unk.RefCount);
            Assert.Equal(2, disp.RefCount);
        }
        // Disposing TempOwnerTable releases its retained COM references.
        Assert.Equal(1, unk.RefCount);
        Assert.Equal(1, disp.RefCount);
        Assert.Equal(unk.AddRefCount, unk.ReleaseCount);
        Assert.Equal(disp.AddRefCount, disp.ReleaseCount);

        // 2. TryRegister failure (capacity exhausted) immediately releases its AddRef and unwinds earlier handles.
        using (var fullTable = new TempOwnerTable(tableIncarnation: 8, maxEntries: 1))
        {
            var ctx = new TempCodecContext(ownerTable: fullTable);
            var c0 = new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = unk.Pointer };
            var c1 = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = disp.Pointer };

            Assert.False(TempRecordCodec.TryEncode([c0, c1], 2, 0, 1, 0, out _, out SqlFailure? fail, ctx));
            Assert.Equal(SqlFailureKind.ResourceLimit, fail!.Kind);
            Assert.Equal(0, fullTable.ActiveCount);
            Assert.Equal(1, unk.RefCount);
            Assert.Equal(1, disp.RefCount);
        }

        // 3. Partial-encode failure on a later unsupported cell unwinds earlier registered COM handles.
        using (var table = new TempOwnerTable(tableIncarnation: 9, maxEntries: 4))
        {
            var ctx = new TempCodecContext(ownerTable: table);
            var c0 = new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = unk.Pointer };
            var badCell = new NativeVariant { Vt = (ushort)VarType.Record };

            Assert.False(TempRecordCodec.TryEncode([c0, badCell], 3, 0, 1, 0, out _, out SqlFailure? fail, ctx));
            Assert.Equal("TempWork.UnsupportedVarType", fail!.FailureCode);
            Assert.Equal(0, table.ActiveCount);
            Assert.Equal(1, unk.RefCount);
        }

        // 4. Partial-encode exceeding MaxRecordFrameBytes unwinds all registered COM handles.
        using (var table = new TempOwnerTable(tableIncarnation: 10, maxEntries: 4))
        {
            // Header (32) + one OwnerTableHandle cell (8 + 12 = 20) = 52; second cell pushes to 72 > maxRecordFrameBytes 60.
            var ctx = new TempCodecContext(ownerTable: table, maxRecordFrameBytes: 60);
            var c0 = new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = unk.Pointer };
            var c1 = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = disp.Pointer };

            Assert.False(TempRecordCodec.TryEncode([c0, c1], 4, 0, 1, 0, out _, out SqlFailure? fail, ctx));
            Assert.Equal("Resource.TempRecordFrameTooLarge", fail!.FailureCode);
            Assert.Equal(0, table.ActiveCount);
            Assert.Equal(1, unk.RefCount);
            Assert.Equal(1, disp.RefCount);
        }

        // 5. Partial-decode failure after cell 0 succeeded releases cell 0's decoded COM reference via ReleaseInitialized.
        using (var table = new TempOwnerTable(tableIncarnation: 11, maxEntries: 4))
        {
            var ctx = new TempCodecContext(ownerTable: table);
            var c0 = new NativeVariant { Vt = (ushort)VarType.Unknown, Pointer = unk.Pointer };
            var c1 = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = disp.Pointer };

            Assert.True(TempRecordCodec.TryEncode([c0, c1], 5, 0, 1, 0, out byte[] frame, out _, ctx));
            Assert.Equal(2, unk.RefCount);
            Assert.Equal(2, disp.RefCount);

            // Release slot 1 (disp) so decoding cell 1 fails with StaleOwnerGeneration AFTER cell 0 already AddRef'd unk.
            var staleHandle = new TempOwnerHandle(table.TableIncarnation, SlotIndex: 1, Generation: 1);
            Assert.True(table.TryRelease(staleHandle, out _));
            Assert.Equal(1, disp.RefCount);

            Assert.False(TempRecordCodec.TryDecode(frame, out _, out _, out _, out SqlFailure? decFail, context: ctx));
            Assert.Equal("TempWork.StaleOwnerGeneration", decFail!.FailureCode);
            // unk must still be at refcount 2 (1 caller + 1 table), NOT 3!
            Assert.Equal(2, unk.RefCount);
        }
        Assert.Equal(1, unk.RefCount);
        Assert.Equal(1, disp.RefCount);
    }

    // =================================================================================================================
    // Cluster A — Deliverable 2: Exact transitive RelationalOrder & matching RelationalHash (BUG-CRB-015)
    // =================================================================================================================

    [Fact]
    public void RelationalOrder_and_RelationalHash_form_strict_transitive_preorder_with_hash_congruence_across_numeric_types()
    {
        NativeVariant[] values =
        [
            new() { Vt = (ushort)VarType.R8, Double = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8_0000_0000_0000UL)) }, // -NaN
            new() { Vt = (ushort)VarType.R8, Double = double.NegativeInfinity },
            new() { Vt = (ushort)VarType.I8, Int64 = long.MinValue },                                                            // -2^63
            new() { Vt = (ushort)VarType.R8, Double = -9223372036854775808.0 },                                                  // -2^63 exact
            new() { Vt = (ushort)VarType.I8, Int64 = long.MinValue + 1 },                                                        // -2^63 + 1
            new() { Vt = (ushort)VarType.I8, Int64 = -(1L << 53) - 1 },                                                          // -2^53 - 1
            new() { Vt = (ushort)VarType.I8, Int64 = -(1L << 53) },                                                              // -2^53
            new() { Vt = (ushort)VarType.R8, Double = -9007199254740992.0 },                                                     // -2^53 exact
            new() { Vt = (ushort)VarType.Currency, Int64 = long.MinValue },                                                      // Currency min
            new() { Vt = (ushort)VarType.Currency, Int64 = -9223372036854770000L },                                              // -922337203685477.0000
            new() { Vt = (ushort)VarType.I8, Int64 = -922337203685477L },
            new() { Vt = (ushort)VarType.R8, Double = -922337203685477.0 },
            new() { Vt = (ushort)VarType.R8, Double = -1.5 },
            new() { Vt = (ushort)VarType.Currency, Int64 = -15000 },                                                             // -1.5000
            new() { Vt = (ushort)VarType.I4, Int64 = -1 },
            new() { Vt = (ushort)VarType.I2, Int64 = -1 },
            new() { Vt = (ushort)VarType.Bool, Int64 = -1 },
            new() { Vt = (ushort)VarType.R8, Double = -double.Epsilon },                                                         // negative subnormal
            new() { Vt = (ushort)VarType.R8, Double = -0.0 },
            new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(-0.0f) },
            new() { Vt = (ushort)VarType.R8, Double = +0.0 },
            new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(+0.0f) },
            new() { Vt = (ushort)VarType.Date, Double = 0.0 },
            new() { Vt = (ushort)VarType.I8, Int64 = 0 },
            new() { Vt = (ushort)VarType.I4, Int64 = 0 },
            new() { Vt = (ushort)VarType.UI1, Int64 = 0 },
            new() { Vt = (ushort)VarType.Bool, Int64 = 0 },
            new() { Vt = (ushort)VarType.Currency, Int64 = 0 },
            new() { Vt = (ushort)VarType.R8, Double = double.Epsilon },                                                          // positive subnormal
            new() { Vt = (ushort)VarType.Currency, Int64 = 1 },                                                                  // 0.0001 exact
            new() { Vt = (ushort)VarType.R8, Double = 0.0001 },                                                                  // binary64 > 1/10000
            new() { Vt = (ushort)VarType.Currency, Int64 = 2500 },                                                               // 0.2500 exact
            new() { Vt = (ushort)VarType.R8, Double = 0.25 },
            new() { Vt = (ushort)VarType.R4, Int64 = BitConverter.SingleToInt32Bits(0.25f) },
            new() { Vt = (ushort)VarType.UI1, Int64 = 1 },
            new() { Vt = (ushort)VarType.I2, Int64 = 1 },
            new() { Vt = (ushort)VarType.I8, Int64 = 1 },
            new() { Vt = (ushort)VarType.Currency, Int64 = 10000 },
            new() { Vt = (ushort)VarType.R8, Double = 1.0 },
            new() { Vt = (ushort)VarType.Date, Double = 1.0 },
            new() { Vt = (ushort)VarType.Currency, Int64 = 625L * ((1L << 53) + 1) },                                            // 54-bit odd dyadic Currency (non-exact-double)
            new() { Vt = (ushort)VarType.Currency, Int64 = 625L * ((1L << 53) + 2) },                                            // exact-double dyadic Currency (2^49 + 0.125)
            new() { Vt = (ushort)VarType.R8, Double = (double)(1L << 49) + 0.125 },                                              // 2^49 + 0.125 exact
            new() { Vt = (ushort)VarType.Currency, Int64 = 9223372036854770000L },                                               // 922337203685477.0000
            new() { Vt = (ushort)VarType.I8, Int64 = 922337203685477L },
            new() { Vt = (ushort)VarType.R8, Double = 922337203685477.0 },
            new() { Vt = (ushort)VarType.Currency, Int64 = 9223372036854770001L },                                               // 922337203685477.0001
            new() { Vt = (ushort)VarType.Currency, Int64 = long.MaxValue - 1 },
            new() { Vt = (ushort)VarType.Currency, Int64 = long.MaxValue },
            new() { Vt = (ushort)VarType.I8, Int64 = (1L << 53) },                                                               // 2^53
            new() { Vt = (ushort)VarType.R8, Double = 9007199254740992.0 },                                                      // 2^53 exact
            new() { Vt = (ushort)VarType.I8, Int64 = (1L << 53) + 1 },                                                           // 2^53 + 1
            new() { Vt = (ushort)VarType.I8, Int64 = (1L << 53) + 2 },                                                           // 2^53 + 2
            new() { Vt = (ushort)VarType.R8, Double = 9007199254740994.0 },                                                      // 2^53 + 2 exact
            new() { Vt = (ushort)VarType.I8, Int64 = long.MaxValue - 1 },
            new() { Vt = (ushort)VarType.I8, Int64 = long.MaxValue },                                                            // 2^63 - 1
            new() { Vt = (ushort)VarType.R8, Double = 9223372036854775808.0 },                                                   // 2^63
            new() { Vt = (ushort)VarType.R8, Double = double.PositiveInfinity },
            new() { Vt = (ushort)VarType.R8, Double = BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0000L) },                  // +NaN
        ];

        const ulong seed = 0x1234_5678_9ABC_DEF0UL;
        var hashes = new ulong[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            Assert.True(RelationalHash.TryHashValue(values[i], GeneralCollation, seed, false, false, out hashes[i]));
        }

        var cmpMatrix = new int[values.Length, values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            for (int j = 0; j < values.Length; j++)
            {
                Assert.True(RelationalOrder.TryCompare(values[i], values[j], GeneralCollation, out int c));
                cmpMatrix[i, j] = Math.Sign(c);
            }
        }

        // Verify reflexivity, antisymmetry, and hash congruence on all pairs.
        for (int i = 0; i < values.Length; i++)
        {
            Assert.Equal(0, cmpMatrix[i, i]);
            for (int j = 0; j < values.Length; j++)
            {
                Assert.Equal(-cmpMatrix[i, j], cmpMatrix[j, i]);
                if (cmpMatrix[i, j] == 0)
                {
                    Assert.Equal(hashes[i], hashes[j]);
                }
            }
        }

        // Verify strict transitivity over every triple (i, j, k).
        for (int i = 0; i < values.Length; i++)
        {
            for (int j = 0; j < values.Length; j++)
            {
                int ij = cmpMatrix[i, j];
                if (ij > 0)
                {
                    continue;
                }
                for (int k = 0; k < values.Length; k++)
                {
                    int jk = cmpMatrix[j, k];
                    if (jk > 0)
                    {
                        continue;
                    }
                    int ik = cmpMatrix[i, k];
                    Assert.True(ik <= 0, $"Transitivity failed for ({i}, {j}, {k}): ij={ij}, jk={jk}, ik={ik}");
                    if (ij == 0 && jk == 0)
                    {
                        Assert.Equal(0, ik);
                    }
                    else
                    {
                        Assert.True(ik < 0, $"Strict transitivity failed for ({i}, {j}, {k}): ij={ij}, jk={jk}, ik={ik}");
                    }
                }
            }
        }

        // Spot-check key boundary distinctions that previously broke transitivity under 53-bit double narrowing.
        var i8Pow53 = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 1L << 53 };
        var i8Pow53Plus1 = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = (1L << 53) + 1 };
        var r8Pow53 = new NativeVariant { Vt = (ushort)VarType.R8, Double = 9007199254740992.0 };
        Assert.True(RelationalOrder.TryCompare(i8Pow53, r8Pow53, null, out int eqPow53) && eqPow53 == 0);
        Assert.True(RelationalOrder.TryCompare(r8Pow53, i8Pow53Plus1, null, out int ltPlus1) && ltPlus1 < 0);

        var i8Large = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = 922337203685477L };
        var cyLargeInt = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = 9223372036854770000L };
        var cyLargeFrac = new NativeVariant { Vt = (ushort)VarType.Currency, Int64 = 9223372036854770001L };
        var r8Large = new NativeVariant { Vt = (ushort)VarType.R8, Double = 922337203685477.0 };
        Assert.True(RelationalOrder.TryCompare(i8Large, cyLargeInt, null, out int eqCy) && eqCy == 0);
        Assert.True(RelationalOrder.TryCompare(i8Large, cyLargeFrac, null, out int ltCy) && ltCy < 0);
        Assert.True(RelationalOrder.TryCompare(r8Large, cyLargeFrac, null, out int ltR8Cy) && ltR8Cy < 0);
    }

    // =================================================================================================================
    // Cluster A — Deliverable 3: SpillableAggregateStore.TryCommitCellStep & ExternalMergeSort RunCursor cleanup
    // =================================================================================================================

    [Fact]
    public void SpillableAggregateStore_TryCommitCellStep_releases_superseded_owned_resource_without_freeing_retained_alias()
    {
        using var comA = new FakeComUnknown(initialRefCount: 1);
        using var comB = new FakeComUnknown(initialRefCount: 1);
        using var store = new MemorySqlTempStore();
        var budget = new SqlExecutionBudget(ordinaryLimitBytes: 16384, cleanupReserveBytes: 4096);
        var comparer = new SqlKeyComparer(GeneralCollation);
        using var aggStore = new SpillableAggregateStore(comparer, keyCount: 1, aggregateCount: 1, budget, store);

        var key = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 };
        Assert.True(aggStore.TryGetOrCreateGroup([key], out AggregateGroupState? group, out bool isNew, out SqlFailure? getFail), getFail?.ToString());
        Assert.True(isNew);

        // 1. Commit comA (transferring one owned ref to the accumulator cell).
        _ = SelectValues.AddRefUnknown(comA.Pointer);
        Assert.Equal(2, comA.RefCount);
        var accA = new SqlAggregateAccumulator { Count = 1, Seen = true, Value = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = comA.Pointer } };
        Assert.True(aggStore.TryCommitCellStep(group!, 0, accA, out SqlFailure? f1), f1?.ToString());
        Assert.Equal(2, comA.RefCount);

        // 2. Updating Count while keeping the SAME owned Pointer must NOT release comA.
        SqlAggregateAccumulator accA2 = group!.Accumulators[0];
        accA2.Count = 2;
        Assert.True(aggStore.TryCommitCellStep(group, 0, accA2, out SqlFailure? f2), f2?.ToString());
        Assert.Equal(2, comA.RefCount);

        // 3. Superseding with a distinct COM object comB MUST release comA immediately.
        _ = SelectValues.AddRefUnknown(comB.Pointer);
        Assert.Equal(2, comB.RefCount);
        var accB = new SqlAggregateAccumulator { Count = 3, Seen = true, Value = new NativeVariant { Vt = (ushort)VarType.Dispatch, Pointer = comB.Pointer } };
        Assert.True(aggStore.TryCommitCellStep(group, 0, accB, out SqlFailure? f3), f3?.ToString());
        Assert.Equal(1, comA.RefCount);
        Assert.Equal(2, comB.RefCount);

        // 4. Superseding with a VT_I8 scalar whose integer bits equal comB.Pointer MUST still release comB (different Vt!).
        var accScalarSameBits = new SqlAggregateAccumulator { Count = 4, Seen = true, Value = new NativeVariant { Vt = (ushort)VarType.I8, Int64 = comB.Pointer } };
        Assert.True(aggStore.TryCommitCellStep(group, 0, accScalarSameBits, out SqlFailure? f4), f4?.ToString());
        Assert.Equal(1, comB.RefCount);
    }

    // =================================================================================================================
    // Cluster B — Deliverable 4: ParsePivotClause disposal & lexical scanner alignment (BUG-CRB-023)
    // =================================================================================================================

    [Fact]
    public void ParsePivotClause_early_errors_dispose_parsed_pivot_syntax_and_return_3075()
    {
        // Trailing token before IN (...) and comma before IN (...) both fail 3075 after ExpressionSyntax.ParseFragment
        // has allocated BSTR literals; neither may leak or throw.
        SelectSyntax? s1 = SqlParser.ParseCrosstab(
            "TRANSFORM Count(ID) SELECT ID FROM T GROUP BY ID PIVOT 'alpha' 'beta' IN ('a', 'b')",
            out SqlFailure? f1)?.Select;
        Assert.Null(s1);
        Assert.NotNull(f1);
        Assert.Equal(3075, f1!.Number);

        SelectSyntax? s2 = SqlParser.ParseCrosstab(
            "TRANSFORM Count(ID) SELECT ID FROM T GROUP BY ID PIVOT 'alpha', 'beta' IN ('a', 'b')",
            out SqlFailure? f2)?.Select;
        Assert.Null(s2);
        Assert.NotNull(f2);
        Assert.Equal(3075, f2!.Number);
    }

    [Fact]
    public void ActionSyntax_and_QueryDefinitionCompiler_scan_parameters_semicolon_and_backticks_lexically()
    {
        // Semicolon inside bracketed/backticked PARAMETERS name must not prematurely terminate the PARAMETERS header.
        const string insBracket = "PARAMETERS [p;1] Long; INSERT INTO T (ID) VALUES ([p;1]);";
        const string updBacktick = "PARAMETERS `p;1` Long; UPDATE T SET ID = `p;1`;";
        const string makeBracket = "PARAMETERS [p;1] Long; SELECT ID INTO OutT FROM T WHERE ID = [p;1];";

        Assert.True(ActionParser.IsAction(insBracket));
        Assert.True(ActionParser.IsAction(updBacktick));
        Assert.True(ActionParser.IsAction(makeBracket));
        Assert.True(ActionParser.IsMakeTable(makeBracket));

        Assert.Equal(QueryFamily.Append, QueryDefinitionCompiler.ClassifyFamily(insBracket));
        Assert.Equal(QueryFamily.Update, QueryDefinitionCompiler.ClassifyFamily(updBacktick));
        Assert.Equal(QueryFamily.MakeTable, QueryDefinitionCompiler.ClassifyFamily(makeBracket));

        // Backtick-delimited identifiers named INTO / FROM must not fool HasTopLevelIntoBeforeFrom.
        const string selectBacktickInto = "SELECT `INTO` FROM T";
        const string makeWithBacktickFrom = "SELECT `FROM`, ID INTO OutT FROM T";
        const string selectDateInto = "SELECT #1/1/2025# AS D INTO OutT FROM T";

        Assert.False(ActionParser.HasTopLevelIntoBeforeFrom(selectBacktickInto));
        Assert.False(ActionParser.IsMakeTable(selectBacktickInto));
        Assert.False(ActionParser.IsAction(selectBacktickInto));

        Assert.True(ActionParser.HasTopLevelIntoBeforeFrom(makeWithBacktickFrom));
        Assert.True(ActionParser.IsMakeTable(makeWithBacktickFrom));
        Assert.True(ActionParser.IsAction(makeWithBacktickFrom));

        Assert.True(ActionParser.HasTopLevelIntoBeforeFrom(selectDateInto));
        Assert.True(ActionParser.IsMakeTable(selectDateInto));

        // Dot/bang-qualified INTO/FROM column names must not be misclassified as top-level keywords.
        Assert.False(ActionParser.HasTopLevelIntoBeforeFrom("SELECT T.INTO FROM T"));
        Assert.True(ActionParser.HasTopLevelIntoBeforeFrom("SELECT T.FROM, ID INTO OutT FROM T"));
        Assert.False(ActionParser.HasTopLevelIntoBeforeFrom("SELECT T!INTO FROM T"));
    }

    [Fact]
    public void SqlParser_Complexity_ignores_parentheses_and_AND_inside_brackets_backticks_dates_and_underscored_identifiers()
    {
        // 35 '(' characters inside bracketed/backticked column names must NOT trigger Expression too complex (3075).
        string parenCol = "[" + new string('(', 35) + "Amount (USD)]";
        using SelectSyntax? parsedBracket = SqlParser.Parse($"SELECT {parenCol} FROM T WHERE {parenCol} > 0", out SqlFailure? bracketFail);
        Assert.Null(bracketFail);
        Assert.NotNull(parsedBracket);

        string backtickCol = "`" + new string('(', 35) + "Amount (USD)`";
        using SelectSyntax? parsedBacktick = SqlParser.Parse($"SELECT {backtickCol} FROM T WHERE {backtickCol} > 0", out SqlFailure? backtickFail);
        Assert.Null(backtickFail);
        Assert.NotNull(parsedBacktick);

        // 105 occurrences of A_AND_B (underscore is a word part!) and [A AND B] must NOT trigger 3360/3072 AND-chain limit.
        string sumAndIdentifiers = string.Join(" + ", Enumerable.Repeat("A_AND_B", 105));
        using SelectSyntax? parsedAndIdent = SqlParser.Parse($"SELECT {sumAndIdentifiers} AS Total FROM T", out SqlFailure? identFail);
        Assert.Null(identFail);
        Assert.NotNull(parsedAndIdent);

        string sumBracketAnd = string.Join(" + ", Enumerable.Repeat("[A AND B]", 105));
        using SelectSyntax? parsedBracketAnd = SqlParser.Parse($"SELECT {sumBracketAnd} AS Total FROM T", out SqlFailure? bAndFail);
        Assert.Null(bAndFail);
        Assert.NotNull(parsedBracketAnd);
    }

    [Fact]
    public void DdlParser_ParseCheckExpression_handles_double_quoted_Access_strings_and_escaped_quotes()
    {
        DdlStatement? stmt1 = DdlParser.Parse("CREATE TABLE T (Tag TEXT(20), CONSTRAINT CK_Tag CHECK (Tag <> \")\"))", out SqlFailure? f1, allowAdoCheck: true);
        Assert.Null(f1);
        var ct1 = Assert.IsType<CreateTableStatement>(stmt1);
        DdlTableConstraint ck1 = Assert.Single(ct1.TableConstraints, c => c.Kind == DdlConstraintKind.Check);
        Assert.Equal("Tag <> \")\"", ck1.CheckExpression);

        DdlStatement? stmt2 = DdlParser.Parse("CREATE TABLE T (Tag TEXT(20), CONSTRAINT CK_Tag CHECK (Tag <> \"\"\"a)b\"\"\"))", out SqlFailure? f2, allowAdoCheck: true);
        Assert.Null(f2);
        var ct2 = Assert.IsType<CreateTableStatement>(stmt2);
        DdlTableConstraint ck2 = Assert.Single(ct2.TableConstraints, c => c.Kind == DdlConstraintKind.Check);
        Assert.Equal("Tag <> \"\"\"a)b\"\"\"", ck2.CheckExpression);

        // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 67, 72):
        // unterminated double-quoted string literal in ADO CHECK fails ACE 3765 ("Syntax error in CHECK constraint clause.").
        DdlStatement? stmtUnterm = DdlParser.Parse("CREATE TABLE T (Tag TEXT(20), CONSTRAINT CK_Tag CHECK (Tag <> \")", out SqlFailure? fUnterm, allowAdoCheck: true);
        Assert.Null(stmtUnterm);
        Assert.NotNull(fUnterm);
        Assert.False(fUnterm!.IsNotModelled);
        Assert.Equal(3765, fUnterm.Number);
        Assert.Equal(SqlMessages.CheckConstraintSyntaxError, fUnterm.Message);

        // Date literals (#...#) are also skipped consistently with other SQL lexical scanners.
        DdlStatement? stmtDate = DdlParser.Parse("CREATE TABLE T (D DATETIME, CONSTRAINT CK_D CHECK (D >= #2025-01-01#))", out SqlFailure? fDate, allowAdoCheck: true);
        Assert.Null(fDate);
        var ctDate = Assert.IsType<CreateTableStatement>(stmtDate);
        DdlTableConstraint ckDate = Assert.Single(ctDate.TableConstraints, c => c.Kind == DdlConstraintKind.Check);
        Assert.Equal("D >= #2025-01-01#", ckDate.CheckExpression);

        // evidence/r-q106-ready-gate/ddl-check-constraints-and-syntax-accdb-mdb (09167f3967.a1 calls 70, 75, 222):
        // unterminated date literal in ADO CHECK fails ACE 3765 ("Syntax error in CHECK constraint clause.").
        DdlStatement? stmtUntermDate = DdlParser.Parse("CREATE TABLE T (D DATETIME, CONSTRAINT CK_D CHECK (D >= #2025-01-01))", out SqlFailure? fUntermDate, allowAdoCheck: true);
        Assert.Null(stmtUntermDate);
        Assert.NotNull(fUntermDate);
        Assert.False(fUntermDate!.IsNotModelled);
        Assert.Equal(3765, fUntermDate.Number);
        Assert.Equal(SqlMessages.CheckConstraintSyntaxError, fUntermDate.Message);
    }

    // =================================================================================================================
    // Cluster C — Deliverable 5: Wave 104 CalcDb.Sql caller wiring (BUG-CRB-033, BUG-CRB-037)
    // =================================================================================================================

    [Fact]
    public void SelectCursor_attachment_FileData_surfaces_corrupt_or_oversized_blob_as_SqlFailure_without_throwing()
    {
        // Read the existing stored FileData blob from the hidden attachment flat table so we can corrupt those exact
        // bytes directly inside an in-memory ACCDB image without altering LVAL page allocation.
        byte[] originalImage = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(CxAttachAccdbSha);
        byte[] storedFileData;
        using (var cleanDb = new WritableSqlFixture(originalImage))
        {
            using BoundSelect? plan = BoundSelect.Prepare("SELECT Name, Att.FileData FROM T WHERE Name = 'p1'", cleanDb, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            using SelectCursor? cursor = SelectCursor.Open(plan!, cleanDb, ResultKind.Dynaset, out SqlFailure? openFail);
            Assert.Null(openFail);
            Assert.NotNull(cursor);
            Assert.Equal(MoveOutcome.Moved, cursor!.MoveFirst());

            CatalogSnapshot catalog = CatalogBootstrap.Open(cleanDb.Cache, FormatDescriptor.Jet4Family, cleanDb.PageCount, out _, readProperties: true)!;
            CatalogEntry tableT = catalog.LocalTables(FormatDescriptor.Jet4Family).First(e => string.Equals(e.Name, "T", StringComparison.OrdinalIgnoreCase));
            IReadOnlyList<ComplexColumnInfo> complexCols = ComplexColumnsCatalog.ReadForTable(cleanDb.Cache, FormatDescriptor.Jet4Family, catalog, cleanDb.PageCount, tableT.Id, out _)!;
            ComplexColumnInfo attInfo = Assert.Single(complexCols, c => c.ComplexTypeObjectId == ComplexColumnsCatalog.ComplexTypeAttachmentObjectId);
            TableDefinition flatTable = cleanDb.EditContext(attInfo.FlatTableName, out _)!.Semantics.Table;
            ColumnDescriptor fileDataCol = flatTable.Columns.First(c => string.Equals(c.Name, "FileData", StringComparison.OrdinalIgnoreCase));
            using RowReader? reader = cleanDb.OpenRows(flatTable, out string? rrFail);
            Assert.NotNull(reader);
            Assert.Null(rrFail);
            RowId? firstRow = reader!.Scan.Next(null);
            Assert.NotNull(firstRow);
            reader.Position(firstRow!.Value);
            FieldResult fr = reader.Read(fileDataCol);
            Assert.True(fr.Succeeded);
            storedFileData = fr.Value.Bytes!;
            Assert.True(storedFileData.Length >= 16);
        }

        int blobOffset = originalImage.AsSpan().IndexOf(storedFileData.AsSpan(0, Math.Min(storedFileData.Length, 32)));
        Assert.True(blobOffset >= 0, "Expected stored FileData bytes inside r-cplx-rebuild-cx-attach image.");

        // Helper to overwrite the stored FileData header/payload in an image copy and assert clean SqlFailure.Open.
        void AssertCorruptBlobReturnsSqlFailure(byte[] corruptPrefix, string expectedNotModelled)
        {
            byte[] mutatedImage = (byte[])originalImage.Clone();
            corruptPrefix.CopyTo(mutatedImage.AsSpan(blobOffset));

            using var db = new WritableSqlFixture(mutatedImage);
            using BoundSelect? plan = BoundSelect.Prepare("SELECT Name, Att.FileData FROM T WHERE Name = 'p1'", db, out SqlFailure? bindFail);
            Assert.Null(bindFail);
            using SelectCursor? cursor = SelectCursor.Open(plan!, db, ResultKind.Dynaset, out SqlFailure? openFail);
            Assert.Null(cursor);
            Assert.NotNull(openFail);
            Assert.True(openFail!.IsNotModelled);
            Assert.Equal(expectedNotModelled, openFail.NotModelled);
        }

        // 1. Corrupt ZLib payload (flag=1, expectedLen=32, garbage ZLib bytes).
        byte[] badZlib = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(badZlib.AsSpan(0, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(badZlib.AsSpan(4, 4), 32u);
        badZlib.AsSpan(8).Fill(0xFF);
        AssertCorruptBlobReturnsSqlFailure(badZlib, "NotModelled.AttachmentBlobCorrupt");

        // 2. Oversized declared uncompressed length (> AttachmentBlobCodec.MaxDecompressedBytes).
        byte[] tooLarge = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(tooLarge.AsSpan(0, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(tooLarge.AsSpan(4, 4), (uint)(AttachmentBlobCodec.MaxDecompressedBytes + 1));
        AssertCorruptBlobReturnsSqlFailure(tooLarge, "NotModelled.AttachmentBlobTooLarge");
    }

    [Fact]
    public void ActionExecutor_and_MultiParticipantOutcomeLedger_surface_BeginTrans_refusals_as_SqlFailure_without_throwing()
    {
        using var db = new WritableSqlFixture(EmptyAccdbSha);
        using var db2 = new WritableSqlFixture(EmptyAccdbSha);

        Assert.True(ActionExecutor.Execute("CREATE TABLE S (ID LONG PRIMARY KEY)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG PRIMARY KEY)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID) VALUES (1)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO S (ID) VALUES (2)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID) VALUES (10)", db, options: 128).Succeeded);
        Assert.True(ActionExecutor.Execute("INSERT INTO T (ID) VALUES (20)", db, options: 128).Succeeded);

        // Queue WholePage deferred close edits across two caches so BeginTrans(out, out) refuses with NotModelled.MultiFileDeferredCloseFlush.
        var dummyWholePage = new PageEdit(2u, new WholePage(new byte[FormatDescriptor.Jet4Family.PageSize]), PageRole.Catalog);
        db.Workspace.AppendDeferredCloseEdits(db.Cache, [dummyWholePage]);
        db.Workspace.AppendDeferredCloseEdits(db2.Cache, [dummyWholePage]);

        // 1. Multi-row INSERT ... SELECT with dbFailOnError (ActionExecutor line ~896): inside statement scope,
        //    BeginTrans(out, out) refuses with NotModelled.PendingDeferredTableDefCloseEdit instead of throwing.
        ActionOutcome insOut = ActionExecutor.Execute("INSERT INTO T (ID) SELECT ID FROM S", db, options: 128);
        Assert.False(insOut.Succeeded);
        Assert.NotNull(insOut.Failure);
        Assert.True(insOut.Failure!.IsNotModelled);
        Assert.Equal("NotModelled.PendingDeferredTableDefCloseEdit", insOut.Failure.NotModelled);

        // 2. Multi-row DELETE with WHERE and dbFailOnError (ActionExecutor DeleteCandidateRows line ~1876).
        ActionOutcome delOut = ActionExecutor.Execute("DELETE FROM T WHERE ID > 0", db, options: 128);
        Assert.False(delOut.Succeeded);
        Assert.NotNull(delOut.Failure);
        Assert.True(delOut.Failure!.IsNotModelled);
        Assert.Equal("NotModelled.PendingDeferredTableDefCloseEdit", delOut.Failure.NotModelled);

        // 3. MultiParticipantOutcomeLedger.TryBeginTransaction (SourceTransactionParticipant line ~242).
        var ledger = new MultiParticipantOutcomeLedger(db.Workspace);
        Assert.False(ledger.TryBeginTransaction(out SqlFailure? ledgerFail));
        Assert.NotNull(ledgerFail);
        Assert.True(ledgerFail!.IsNotModelled);
        Assert.Equal("NotModelled.MultiFileDeferredCloseFlush", ledgerFail.NotModelled);
    }

    [Fact]
    public void BrowserQueryWriteSeam_surfaces_BeginTrans_refusal_and_forwards_overlay_to_QueryCatalog_Read()
    {
        var lockCoordinator = new CooperatingWebLockCoordinator("opfs:default");
        var mount = new BrowserMount("opfs-w106", "opfs:default", "/db", mountIncarnation: 1, allowsDynamicAcquisition: true, allowsCreate: true);
        var backend = new InMemoryBrowserNamespaceBackend(mount);
        byte[] emptyBytes = ArtifactStore.ForRepository(SqlFixture.Root()).ReadAll(EmptyAccdbSha);
        backend.RegisterFile("a.accdb", emptyBytes, BrowserAccessRights.ReadWrite);
        backend.RegisterFile("b.accdb", emptyBytes, BrowserAccessRights.ReadWrite);

        using var cohort = new BrowserDynamicBrokerCohort(mount, backend, new BrowserDynamicCohortOptions { LockCoordinator = lockCoordinator });
        using var acquirer = new BrowserDynamicRouteAcquirer(cohort, ownsCohort: false);
        using var routeProvider = new BrowserDynamicPathRouteProvider(acquirer, ownsAcquirer: false);
        var seam = new BrowserQueryWriteSeam(new BrowserQueryWriteOptions { SpillBrokerCohortProvider = () => acquirer.Cohort });

        var binding = new ActiveDeploymentBinding
        {
            HostBinding = new HostBindingId(10601),
            ProgramGeneration = new ProgramGenerationId(1),
            TargetKind = DeploymentTargetKind.Wasm32Browser,
            TargetDeclaration = TargetDeclarations.Wasm32Ilp32,
            MemoryDomain = new MemoryDomainId("wasm32-linear-w106"),
            CallDomain = new CallDomainId("wasm32-call-w106"),
            Allocators = new AllocatorDomainDescriptor("bstr", "sa", "task", "int"),
            RuntimeOwner = new RuntimeOwnerId("w106-test"),
            ExecutionProfile = new BrowserExecutionProfile
            {
                CallerWorkerId = "caller-w106",
                LifecycleSupervisorId = "sup-w106",
                StorageBrokerId = "broker-w106",
                StorageBrokerCanInvokeRuntime = false,
                SuspensionPolicy = SuspensionPolicy.BlockedCallerLocal,
                IsPrestagedOnly = false,
                DefaultDatabaseRoute = StorageRouteKind.BrokerOwnedHandle,
            },
            StorageProfile = new StorageProfileDescriptor
            {
                RouteKind = StorageRouteKind.BrokerOwnedHandle,
                ByteTransfers = ByteTransferSemantics.PositionedReadWriteWithProvedPrefix,
                LockAdmission = LockAdmissionSemantics.BrowserExclusiveSyncHandle,
                IncarnationIdentity = IncarnationIdentitySemantics.CanonicalEntryKeyAndSessionIncarnation,
                Enumeration = NamespaceEnumerationSemantics.DynamicNamespaceEnumeration,
                Updates = UpdateMutationSemantics.CreateAndInPlaceWrite,
                TransactionScope = TransactionScopeSemantics.SingleDomainLocalLockersOnly,
                ObservedDurability = ObservedDurabilitySemantics.CloseDoesNotFlush,
                SupportsTruncate = true,
                EvidenceProvenance = "ConstructedModel:W-08/browser-query-write",
            },
            RetainedOwners = ["wasm-linear-mem", "opfs-w106-broker"],
        };

        PortableServiceResult<BrowserPortableCallerRuntime> rtRes = BrowserPortableCallerRuntime.TryCreateForBrowser(binding, routeProvider, queryWriteSeam: seam);
        Assert.True(rtRes.Succeeded, rtRes.Failure?.ToString());
        using BrowserPortableCallerRuntime runtime = rtRes.Value!;

        using var ws = Assert.IsType<BrowserWorkspaceSession>(seam.CreateWorkspaceSession(runtime));

        // Open two writable browser databases via BrowserDynamicPathRouteProvider + BrowserDatabaseReader + BrowserQueryWriteSeam.
        BrowserOpenRouteRequest reqA = new("/db/a.accdb", ReadOnly: false, Exclusive: false, Connect: "", binding, runtime.RuntimeDomain.CallDomain, CancellationToken.None) { AllowWritable = true };
        BrowserRouteAcquireResult leaseARes = routeProvider.TryAcquire(reqA);
        Assert.True(leaseARes.Succeeded, leaseARes.Failure?.ToString());
        using BrowserOpenRouteLease leaseA = leaseARes.Lease!;
        BrowserDatabaseOpenResult openARes = BrowserDatabaseReader.TryOpen(
            leaseA.CacheSession,
            new BrowserDatabaseOpenOptions { OwnsCacheSession = false });
        Assert.True(openARes.Succeeded, openARes.Failure?.ToString());
        using BrowserDatabaseReader readerA = openARes.Reader!;
        PortableServiceResult<IBrowserDatabaseQueryWriteSession> sessARes = seam.AttachDatabaseSession(ws, readerA, leaseA, readOnly: false);
        Assert.True(sessARes.Succeeded, sessARes.Failure?.ToString());
        using var dbA = Assert.IsType<BrowserSqlDatabaseSession>(sessARes.Value!);

        BrowserOpenRouteRequest reqB = new("/db/b.accdb", ReadOnly: false, Exclusive: false, Connect: "", binding, runtime.RuntimeDomain.CallDomain, CancellationToken.None) { AllowWritable = true };
        BrowserRouteAcquireResult leaseBRes = routeProvider.TryAcquire(reqB);
        Assert.True(leaseBRes.Succeeded, leaseBRes.Failure?.ToString());
        using BrowserOpenRouteLease leaseB = leaseBRes.Lease!;
        BrowserDatabaseOpenResult openBRes = BrowserDatabaseReader.TryOpen(
            leaseB.CacheSession,
            new BrowserDatabaseOpenOptions { OwnsCacheSession = false });
        Assert.True(openBRes.Succeeded, openBRes.Failure?.ToString());
        using BrowserDatabaseReader readerB = openBRes.Reader!;
        PortableServiceResult<IBrowserDatabaseQueryWriteSession> sessBRes = seam.AttachDatabaseSession(ws, readerB, leaseB, readOnly: false);
        Assert.True(sessBRes.Succeeded, sessBRes.Failure?.ToString());
        using var dbB = Assert.IsType<BrowserSqlDatabaseSession>(sessBRes.Value!);

        // 1. Overlay QueryCatalog.Read (constructor line ~818 & ReloadCatalogCore line ~1777):
        //    Create table T on dbA, synthesize valid saved-query page diffs in an isolated copy, stage them into
        //    dbA's depth-1 overlay ONLY, and verify both RefreshCatalog() and a fresh session see the uncommitted query.
        Assert.True(ActionExecutor.Execute("CREATE TABLE T (ID LONG PRIMARY KEY)", dbA, options: 128).Succeeded);
        Assert.Equal(MutationOpen.None, ws.Coordinator.PublishCloseCommit(readerA.CacheSession.Cache).Open);

        int pageSize = FormatDescriptor.Jet4Family.PageSize;
        byte[] baseSnapshot = new byte[checked((int)(dbA.PageCount * (ulong)pageSize))];
        Assert.Equal((ulong)baseSnapshot.Length, leaseA.CacheSession.File.ReadAt(0, baseSnapshot).ProvenPrefixBytes);
        byte[] withQuerySnapshot;
        using (var shadow = new WritableSqlFixture(baseSnapshot))
        {
            SchemaWriter? sw = shadow.OpenSchemaWriter(out string? swFail);
            Assert.NotNull(sw);
            Assert.Null(swFail);
            QueryDefinitionCompilation compiled = QueryDefinitionCompiler.Compile("SELECT ID FROM T");
            Assert.True(compiled.Succeeded, compiled.Failure?.ToString());
            var req = new CreateQueryDefRequest("QOverlayW106", compiled.Family, compiled.Rows!);
            SchemaOutcome created = sw!.CreateQueryDef(shadow.Workspace, req, dbA.NowDateBits(), dbA.NowDateBits(), out _);
            Assert.True(created.Succeeded, created.Refused?.NotWritten ?? created.Accepted.Detail);
            withQuerySnapshot = shadow.Image.Snapshot();
        }

        ulong afterPages = (ulong)(withQuerySnapshot.Length / pageSize);
        var overlayEdits = new List<PageEdit>();
        var overlayLocks = new List<LockResource>();
        for (uint p = 0; p < afterPages; p++)
        {
            ReadOnlySpan<byte> afterPage = withQuerySnapshot.AsSpan((int)(p * (uint)pageSize), pageSize);
            bool changed = (p + 1) * (ulong)pageSize > (ulong)baseSnapshot.Length
                || !afterPage.SequenceEqual(baseSnapshot.AsSpan((int)(p * (uint)pageSize), pageSize));
            if (changed)
            {
                overlayEdits.Add(new PageEdit(p, new WholePage(afterPage.ToArray()), PageRole.Catalog));
                overlayLocks.Add(new LockResource(p, LockPurpose.TableDef));
            }
        }
        Assert.NotEmpty(overlayEdits);

        Assert.Null(ws.BeginTrans());
        using MutationSemantics objSem = MutationSemantics.Compile(
            "MSysObjects",
            dbA.CurrentCatalog.ObjectTable,
            null,
            new ExpressionRuleBinder(dbA.Context),
            FormatDescriptor.Jet4Family.IndexDescriptor);
        AcceptOutcome accept = ws.Coordinator.AcceptSchemaChange(
            readerA.CacheSession.Cache,
            objSem,
            participant =>
            {
                foreach (PageEdit edit in overlayEdits)
                {
                    _ = participant.Edit(edit.Page, edit.Delta);
                }
                return new CompiledChange(new PhysicalChange(readerA.CacheSession.Cache, overlayEdits, overlayLocks), null);
            },
            baseExtentPages: afterPages);
        Assert.True(accept.Accepted, accept.Detail ?? accept.Error?.Describe());

        // ReloadCatalogCore path (~1777).
        dbA.RefreshCatalog();
        Assert.True(dbA.IsQuery("QOverlayW106"));
        string? overlaySql = dbA.SavedSelectSql("QOverlayW106");
        Assert.NotNull(overlaySql);
        Assert.Contains("SELECT", overlaySql, StringComparison.OrdinalIgnoreCase);

        // Constructor path (~818) over the same active workspace overlay.
        PortableServiceResult<IBrowserDatabaseQueryWriteSession> sessA2Res = seam.AttachDatabaseSession(ws, readerA, leaseA, readOnly: true);
        Assert.True(sessA2Res.Succeeded, sessA2Res.Failure?.ToString());
        using (var dbA2 = Assert.IsType<BrowserSqlDatabaseSession>(sessA2Res.Value!))
        {
            Assert.True(dbA2.IsQuery("QOverlayW106"));
            Assert.Equal(overlaySql, dbA2.SavedSelectSql("QOverlayW106"));
        }

        // Rollback clears the overlay and RefreshCatalog drops the uncommitted query.
        Assert.Null(ws.Rollback());
        dbA.RefreshCatalog();
        Assert.Null(dbA.SavedSelectSql("QOverlayW106"));

        // 2. BrowserWorkspaceSession.BeginTrans (~606) surfaces multi-file deferred-close refusal cleanly without throwing.
        var dummyWholePage = new PageEdit(2u, new WholePage(new byte[pageSize]), PageRole.Catalog);
        ws.Coordinator.AppendDeferredCloseEdits(readerA.CacheSession.Cache, [dummyWholePage]);
        ws.Coordinator.AppendDeferredCloseEdits(readerB.CacheSession.Cache, [dummyWholePage]);

        PortableServiceFailure? beginFailure = ws.BeginTrans();
        Assert.NotNull(beginFailure);
        Assert.Equal("NotModelled.MultiFileDeferredCloseFlush", beginFailure!.Code);

        // Clean up deferred edits so dispose doesn't attempt to flush dummy page bytes.
        ws.Coordinator.ClearDeferredCloseEdits(readerA.CacheSession.Cache);
        ws.Coordinator.ClearDeferredCloseEdits(readerB.CacheSession.Cache);
    }
}
