using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;

using CalcDb.Expressions.Host;
using CalcDb.Format;
using CalcDb.Foundation;
using CalcDb.Isam;
using CalcDb.Values;
using CalcDb.Values.Scalar;

namespace CalcDb.Expressions.Tests;

/// <summary>
/// Wave R4 unit tests for immutable thread-safe <see cref="ExpressionProgram"/>, re-entrant disposable
/// <see cref="ExpressionEvaluator"/>, semantic-tag-preserving <see cref="EvalCell"/> / <see cref="EvalRow"/> /
/// <see cref="TupleSchema"/> / <see cref="ITupleExpressionRow"/>, explicit slot opcodes, odd-byte BSTR safety
/// (<c>C-8</c>, <c>II-02 §3</c>, <c>T-INT-36</c>), and zero-<c>SAFEARRAY</c> <c>DATETIME2</c>/Binary filtering
/// (<c>Perf-8</c>).
/// </summary>
public sealed class ExpressionProgramAndEvaluatorTests
{
    private static readonly ExpressionContext QueryContext = new(
        1033,
        TextCompareMode.Database,
        DatabaseCollation.For(new TextSortOrder(1033, 0, 0)),
        ExpressionUse.Query);

    [Fact]
    public async Task ExpressionProgram_is_immutable_thread_safe_and_reentrant_across_concurrent_evaluators()
    {
        var schema = new ArenaTestSchema(
            new Dictionary<string, SlotBinding>(StringComparer.OrdinalIgnoreCase)
            {
                ["x"] = new(0, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0),
                ["p"] = new(100, VarType.Bstr, StaticType.Value, OperandOrigin.Parameter, IsDeclaredParameter: true, Arena: SlotArenaKind.Param, ArenaIndex: 0),
            });

        ExpressionProgram? program = ExpressionProgram.Compile("([x] * 3 + 1) & '-' & [p] & '-ok'", schema, QueryContext, out ExpressionFailure? failure);
        Assert.Null(failure);
        Assert.NotNull(program);
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(ExpressionProgram)));
        Assert.True(program!.UsesSlots);
        Assert.False(program.IsConstant);

        // 4 concurrent tasks sharing ONE immutable ExpressionProgram, each with its own ExpressionEvaluator.
        Task[] tasks = new Task[4];
        for (int worker = 0; worker < tasks.Length; worker++)
        {
            int workerId = worker;
            tasks[worker] = Task.Run(() =>
            {
                using ExpressionEvaluator eval = program.CreateEvaluator();
                using OwnedVariant tag = OwnedVariant.FromText($"w{workerId}");
                var row = new TupleRowStub(
                    tupleCols: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 0 })],
                    @params: [EvalCell.Of(ReadVariant(tag))]);

                for (int i = 0; i < 400; i++)
                {
                    int x = (workerId * 1000) + i;
                    row.SetTupleColumn(0, EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)x }));
                    Assert.True(eval.EvaluateCell(row, out EvalCell cell, out ExpressionFailure? evalFail), evalFail?.ToString());
                    Assert.Null(evalFail);
                    Assert.Equal((ushort)VarType.Bstr, cell.Value.Vt);
                    string expected = string.Create(CultureInfo.InvariantCulture, $"{(x * 3) + 1}-w{workerId}-ok");
                    Assert.Equal(expected, Bstrs.Chars(cell.Value.Pointer).ToString());
                }

                // Constant BSTRs ('-' and '-ok') were materialized at most once each per evaluator across all 400 rows.
                Assert.Equal(2, eval.ConstantBstrMaterializations);
            });
        }

        await Task.WhenAll(tasks);

        // Re-entrant nested evaluation: an outer evaluator invokes an inner evaluator from the SAME ExpressionProgram
        // inside EvaluateDomain without corrupting the outer evaluator's stack, temps, or constant BSTRs.
        var reentrantSchema = new DomainReentrantSchema();
        ExpressionProgram? reentrantProgram = ExpressionProgram.Compile("[x] + DLookup('v', 'T')", reentrantSchema, QueryContext, out ExpressionFailure? subFail);
        Assert.Null(subFail);
        Assert.NotNull(reentrantProgram);

        using ExpressionEvaluator outerEval = reentrantProgram!.CreateEvaluator();
        var outerRow = new ReentrantRow(reentrantProgram, xValue: 10, depth: 0);
        Assert.True(outerEval.EvaluateCell(outerRow, out EvalCell reentrantCell, out ExpressionFailure? reentrantFail), reentrantFail?.ToString());
        Assert.Null(reentrantFail);
        // depth 0: 10 + (depth 1: 20 + (depth 2: 30 + 100)) = 160
        Assert.Equal(160, (int)reentrantCell.Value.Int64);
    }

    [Fact]
    public void ExpressionProgram_preserves_odd_byte_BSTR_constants_and_frees_materialized_BSTRs_per_evaluator()
    {
        byte[] odd3 = [0x41, 0x00, 0x42];
        byte[] odd1 = [0x5A];

        // 1. Direct ConstantEntry.FromBstrBytes -> ExpressionProgram.FromConstant (no unmanaged handle on program).
        ConstantEntry entry3 = ConstantEntry.FromBstrBytes(odd3);
        Assert.Equal(VarType.Bstr, entry3.VarType);
        Assert.False(entry3.IsNullBstr);
        Assert.Equal(3, entry3.Bytes.Length);
        Assert.Equal(odd3, entry3.Bytes.ToArray());

        ExpressionProgram constProg = ExpressionProgram.FromConstant(entry3, QueryContext);
        Assert.False(typeof(IDisposable).IsAssignableFrom(typeof(ExpressionProgram)));
        ConstantEntry storedConst = Assert.Single(constProg.ConstantPool, static c => c.VarType == VarType.Bstr);
        Assert.Equal(odd3, storedConst.Bytes.ToArray());

        // 2. Bind from a SyntaxNode holding an odd-byte BSTR, then immediately free the parse-time BSTR
        //    before any evaluator is created (proving ExpressionProgram copied raw bytes and holds no raw IntPtr).
        nint parseTimeOddBstr = Bstrs.FromBytes(odd1);
        ExpressionProgram? boundOddProgram;
        try
        {
            var oddNode = new SyntaxNode
            {
                Kind = SyntaxKind.Literal,
                Literal = LiteralKind.Text,
                Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = parseTimeOddBstr },
                Text = "Z",
                Offset = 0,
            };
            boundOddProgram = ExpressionProgram.Bind(oddNode, new EmptySchema(), QueryContext, out ExpressionFailure? bindFail);
            Assert.Null(bindFail);
            Assert.NotNull(boundOddProgram);
        }
        finally
        {
            Bstrs.Free(parseTimeOddBstr);
        }

        // Evaluate odd3 across two independent evaluators; disposing eval1 must leave eval2 completely intact.
        ExpressionEvaluator eval1 = constProg.CreateEvaluator();
        ExpressionEvaluator eval2 = constProg.CreateEvaluator();
        try
        {
            Assert.True(eval1.Evaluate(EmptyRow.Instance), eval1.LastFailure?.ToString());
            Assert.True(eval2.Evaluate(EmptyRow.Instance), eval2.LastFailure?.ToString());
            nint ptr1 = eval1.Value.Pointer;
            nint ptr2 = eval2.Value.Pointer;
            Assert.NotEqual((nint)0, ptr1);
            Assert.NotEqual((nint)0, ptr2);
            Assert.NotEqual(ptr1, ptr2);
            Assert.Equal(odd3, Bstrs.Bytes(ptr1).ToArray());
            Assert.Equal(odd3, Bstrs.Bytes(ptr2).ToArray());
            Assert.Equal(1, eval1.ConstantBstrMaterializations);
            Assert.Equal(1, eval2.ConstantBstrMaterializations);

            eval1.Dispose();
            Assert.Equal(1, eval1.ConstantBstrFrees);

            // eval2 still reads the exact odd-byte payload after eval1 freed its copy.
            Assert.True(eval2.Evaluate(EmptyRow.Instance), eval2.LastFailure?.ToString());
            Assert.Equal(odd3, Bstrs.Bytes(eval2.Value.Pointer).ToArray());
            Assert.Equal(1, eval2.ConstantBstrMaterializations);
        }
        finally
        {
            eval1.Dispose();
            eval2.Dispose();
        }
        Assert.Equal(1, eval2.ConstantBstrFrees);

        // Verify boundOddProgram (whose parse-time BSTR was already freed) still yields exact 1-byte BSTR.
        using (ExpressionEvaluator evalOdd1 = boundOddProgram!.CreateEvaluator())
        {
            Assert.True(evalOdd1.Evaluate(EmptyRow.Instance), evalOdd1.LastFailure?.ToString());
            Assert.Equal(odd1, Bstrs.Bytes(evalOdd1.Value.Pointer).ToArray());
        }

        // 3. Odd-byte BSTR functions (StrConv(..., 128), LeftB, MidB) through ExpressionProgram across multiple evaluators.
        ExpressionProgram? lenStrConv = ExpressionProgram.Compile("LenB(StrConv('A', 128))", new EmptySchema(), QueryContext, out ExpressionFailure? f1);
        ExpressionProgram? lenLeftB = ExpressionProgram.Compile("LenB(LeftB('AB', 3))", new EmptySchema(), QueryContext, out ExpressionFailure? f2);
        ExpressionProgram? lenMidB = ExpressionProgram.Compile("LenB(MidB('ABC', 2, 3))", new EmptySchema(), QueryContext, out ExpressionFailure? f3);
        Assert.Null(f1);
        Assert.Null(f2);
        Assert.Null(f3);

        for (int run = 0; run < 2; run++)
        {
            using ExpressionEvaluator e1 = lenStrConv!.CreateEvaluator();
            using ExpressionEvaluator e2 = lenLeftB!.CreateEvaluator();
            using ExpressionEvaluator e3 = lenMidB!.CreateEvaluator();
            Assert.True(e1.Evaluate(EmptyRow.Instance), e1.LastFailure?.ToString());
            Assert.True(e2.Evaluate(EmptyRow.Instance), e2.LastFailure?.ToString());
            Assert.True(e3.Evaluate(EmptyRow.Instance), e3.LastFailure?.ToString());
            Assert.Equal(1, (int)e1.Value.Int64);
            Assert.Equal(3, (int)e2.Value.Int64);
            Assert.Equal(3, (int)e3.Value.Int64);
        }
    }

    [Fact]
    public unsafe void All_five_ColumnSemanticFlags_explicit_slot_opcodes_and_direct_column_descriptors_round_trip()
    {
        // 1. TupleSchema & EvalRow zero-allocation view + FixedFlags | DynamicFlags merging.
        var schemaDesc = new TupleSchema(
        [
            new TupleColumnDescriptor("StoredByte", VarType.UI1, FieldType: 2, FixedFlags: ColumnSemanticFlags.StoredField, SourceSlot: 0, PhysicalColumnNumber: 0),
            new TupleColumnDescriptor("BoolExpr", VarType.I2, FieldType: 1, FixedFlags: ColumnSemanticFlags.Boolean, SourceSlot: 1),
            new TupleColumnDescriptor("GuidCol", VarType.Bstr, FieldType: 15, FixedFlags: ColumnSemanticFlags.Guid, SourceSlot: 2),
            new TupleColumnDescriptor("Dt2Col", VarType.Array | VarType.UI1, FieldType: 26, FixedFlags: ColumnSemanticFlags.ExtendedDateTime, SourceSlot: 3),
            new TupleColumnDescriptor("HexLit", VarType.Array | VarType.UI1, FieldType: 9, FixedFlags: ColumnSemanticFlags.None, HasDynamicFlags: true, SourceSlot: 4),
        ]);

        Assert.Equal(5, schemaDesc.Width);
        Assert.Equal(2, schemaDesc.IndexOf("guidcol"));
        Assert.True(schemaDesc.TryGetIndex("DT2COL", out int dt2Idx));
        Assert.Equal(3, dt2Idx);
        Assert.True(schemaDesc.TryGetColumn("StoredByte", out TupleColumnDescriptor storedByteCol));
        Assert.Equal(ColumnSemanticFlags.StoredField, storedByteCol.FixedFlags);
        Assert.Equal(-1, schemaDesc.IndexOf("Missing"));

        using OwnedVariant guidVar = OwnedVariant.FromText("{guid {11111111-2222-3333-4444-555555555555}}");
        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-07-04 10:20:30.5", out ExtendedDateTimeValue dt2Val));
        byte[] dt2Bytes = ExtendedDateTimeCodec.Encode(dt2Val, ExtendedDateTimeWriteMode.SqlInsert);
        using OwnedVariant dt2Var = CreateByteArrayVariant(dt2Bytes);
        using OwnedVariant hexVar = CreateByteArrayVariant([0xDE, 0xAD]);

        NativeVariant[] rowValues =
        [
            new NativeVariant { Vt = (ushort)VarType.UI1, Int64 = 42 },
            new NativeVariant { Vt = (ushort)VarType.I2, Int64 = 0xFFFF },
            *guidVar.Pointer,
            *dt2Var.Pointer,
            *hexVar.Pointer,
        ];
        ColumnSemanticFlags[] dynamicFlags =
        [
            ColumnSemanticFlags.None,
            ColumnSemanticFlags.None,
            ColumnSemanticFlags.None,
            ColumnSemanticFlags.None,
            ColumnSemanticFlags.ByteLiteral,
        ];

        var evalRow = new EvalRow(schemaDesc, rowValues, dynamicFlags);
        Assert.Equal(5, evalRow.Width);
        Assert.True(evalRow[0].IsStoredField);
        Assert.True(evalRow[1].IsBoolean);
        Assert.True(evalRow[2].IsGuid);
        Assert.True(evalRow[3].IsExtendedDateTime);
        Assert.True(evalRow[4].IsByteLiteral);

        // 2. Explicit slot opcodes (LoadTupleColumn, LoadParam, LoadOuter, LoadComplex, LoadGroupSlot) + LoadField + LoadLegacySlot.
        TableDefinition table = BuildPerf8Table(out ColumnDescriptor idCol, out _, out _, out _);
        var slotSchema = new ArenaTestSchema(
            new Dictionary<string, SlotBinding>(StringComparer.OrdinalIgnoreCase)
            {
                ["tc_byte"] = new(10, VarType.UI1, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0),
                ["tc_bool"] = new(11, VarType.I2, StaticType.Boolean, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 1),
                ["tc_guid"] = new(12, VarType.Bstr, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 2),
                ["tc_dt2"] = new(13, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Derived, IsExtendedDateTime: true, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 3),
                ["tc_hex"] = new(14, VarType.Empty, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 4),
                ["tc_yesno"] = new(15, VarType.Bool, StaticType.Boolean, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 5),
                ["p0"] = new(200, VarType.I4, StaticType.Value, OperandOrigin.Parameter, IsDeclaredParameter: true, Arena: SlotArenaKind.Param, ArenaIndex: 0),
                ["o0"] = new(300, VarType.I4, StaticType.Value, OperandOrigin.Derived, IsOuterCorrelated: true, Arena: SlotArenaKind.Outer, ArenaIndex: 0),
                ["c0"] = new(400, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.Complex, ArenaIndex: 0),
                ["g0"] = new(500, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.GroupSlot, ArenaIndex: 0),
                ["leg0"] = new(600, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.LegacySlot, ArenaIndex: -1),
            },
            table);

        // TryAsDirectColumn vs TryAsDirectTupleColumn
        ExpressionProgram bareField = ExpressionProgram.Compile("ID", slotSchema, QueryContext, out _)!;
        Assert.True(bareField.TryAsDirectColumn(out ColumnBinding directCol));
        Assert.Equal(idCol.Ordinal, directCol.Column.Ordinal);
        Assert.False(bareField.TryAsDirectTupleColumn(out _));

        ExpressionProgram nonBareField = ExpressionProgram.Compile("ID + 1", slotSchema, QueryContext, out _)!;
        Assert.False(nonBareField.TryAsDirectColumn(out _));
        Assert.False(nonBareField.TryAsDirectTupleColumn(out _));

        ExpressionProgram bareTuple = ExpressionProgram.Compile("tc_byte", slotSchema, QueryContext, out _)!;
        Assert.False(bareTuple.TryAsDirectColumn(out _));
        Assert.True(bareTuple.TryAsDirectTupleColumn(out int tcIdx));
        Assert.Equal(0, tcIdx);
        Assert.Equal(10, bareTuple.BareSlot);
        Assert.True(bareTuple.UsesSlotInRange(10, 11));
        Assert.False(bareTuple.UsesSlotInRange(11, 20));

        ExpressionProgram bareParam = ExpressionProgram.Compile("p0", slotSchema, QueryContext, out _)!;
        Assert.False(bareParam.TryAsDirectTupleColumn(out _));
        Assert.True(bareParam.TryGetDirectSlot(out SlotArenaKind paramArena, out int paramIdx, out int paramLegacy));
        Assert.Equal(SlotArenaKind.Param, paramArena);
        Assert.Equal(0, paramIdx);
        Assert.Equal(200, paramLegacy);

        // Simple outer / param equality fast-path parity with explicit arena opcodes.
        ExpressionProgram outerEq = ExpressionProgram.Compile("ID = o0", slotSchema, QueryContext, out _)!;
        Assert.True(outerEq.TryGetSimpleFieldOuterEquality(300, 310, out ColumnBinding eqField1, out int eqOuterIdx, out bool eqOuterInt));
        Assert.Equal(idCol.Ordinal, eqField1.Column.Ordinal);
        Assert.Equal(0, eqOuterIdx);
        Assert.True(eqOuterInt);

        ExpressionProgram paramEq = ExpressionProgram.Compile("ID = p0", slotSchema, QueryContext, out _)!;
        Assert.True(paramEq.TryGetSimpleFieldConstantOrParamEquality(200, 210, out ColumnBinding eqField2, out _, out int eqParamIdx, out bool eqIsConst, out bool eqParamInt));
        Assert.Equal(idCol.Ordinal, eqField2.Column.Ordinal);
        Assert.False(eqIsConst);
        Assert.Equal(0, eqParamIdx);
        Assert.True(eqParamInt);

        // Evaluate all 5 arenas via ITupleExpressionRow.
        var tupleRow = new TupleRowStub(
            tupleCols:
            [
                evalRow[0],
                evalRow[1],
                evalRow[2],
                evalRow[3],
                evalRow[4],
                EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.Bool, Int64 = 0xFFFF }, ColumnSemanticFlags.StoredField),
            ],
            @params: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 7 })],
            outers: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 11 })],
            complex: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 13 })],
            groups: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 17 })],
            legacySlots: new Dictionary<int, NativeVariant>
            {
                [600] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 19 },
            });

        ExpressionProgram arenaSum = ExpressionProgram.Compile("p0 + o0 + c0 + g0 + leg0", slotSchema, QueryContext, out ExpressionFailure? sumFail)!;
        Assert.Null(sumFail);
        using (ExpressionEvaluator sumEval = arenaSum.CreateEvaluator())
        {
            Assert.True(sumEval.EvaluateCell(tupleRow, out EvalCell sumCell, out ExpressionFailure? evalFail), evalFail?.ToString());
            Assert.Equal(7 + 11 + 13 + 17 + 19, (int)sumCell.Value.Int64);
        }

        // Fallback when evaluating explicit arena opcodes against a plain IExpressionRow (not ITupleExpressionRow).
        var plainLegacyRow = new LegacyOnlyRow(new Dictionary<int, NativeVariant>
        {
            [200] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 1 },
            [300] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 2 },
            [400] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 3 },
            [500] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 4 },
            [600] = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 5 },
        });
        using (ExpressionEvaluator fallbackEval = arenaSum.CreateEvaluator())
        {
            Assert.True(fallbackEval.Evaluate(plainLegacyRow), fallbackEval.LastFailure?.ToString());
            Assert.Equal(15, (int)fallbackEval.Value.Int64);
        }

        // Verify ALL 5 ColumnSemanticFlags preserve ACE behavior AND round-trip via EvaluateCell:
        // (a) StoredField on VT_UI1 -> VarType = 3 (Long), and StoredField on VT_BOOL -> VarType = 2 (Integer).
        using (ExpressionEvaluator e = ExpressionProgram.Compile("VarType(tc_byte)", slotSchema, QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.Evaluate(tupleRow), e.LastFailure?.ToString());
            Assert.Equal(3, (int)e.Value.Int64);
        }
        using (ExpressionEvaluator e = ExpressionProgram.Compile("VarType(tc_yesno)", slotSchema, QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.Evaluate(tupleRow), e.LastFailure?.ToString());
            Assert.Equal(2, (int)e.Value.Int64);
        }
        using (ExpressionEvaluator e = bareTuple.CreateEvaluator())
        {
            Assert.True(e.EvaluateCell(tupleRow, out EvalCell cell, out _));
            Assert.True(cell.IsStoredField);
        }

        // (b) Boolean tag on VT_I2 -> VarType = 11, TypeName = "Boolean", EvaluateCell preserves IsBoolean.
        using (ExpressionEvaluator e = ExpressionProgram.Compile("VarType(tc_bool)", slotSchema, QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.Evaluate(tupleRow), e.LastFailure?.ToString());
            Assert.Equal(11, (int)e.Value.Int64);
        }
        using (ExpressionEvaluator e = ExpressionProgram.Compile("CBool(1)", new EmptySchema(), QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.EvaluateCell(EmptyRow.Instance, out EvalCell cell, out _));
            Assert.True(cell.IsBoolean);
            Assert.Equal(ColumnSemanticFlags.Boolean, e.ValueFlags);
        }

        // (c) Guid tag -> CStr strips "{guid ...}" wrapper, Val returns 0.0, EvaluateCell preserves IsGuid.
        using (ExpressionEvaluator e = ExpressionProgram.Compile("CStr(tc_guid)", slotSchema, QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.Evaluate(tupleRow), e.LastFailure?.ToString());
            Assert.Equal("{11111111-2222-3333-4444-555555555555}", Bstrs.Chars(e.Value.Pointer).ToString());
        }
        using (ExpressionEvaluator e = ExpressionProgram.Bind(new SyntaxNode { Kind = SyntaxKind.Name, Text = "tc_guid" }, slotSchema, QueryContext, allowBareBinary: false, out _, allowBareGuid: true)!.CreateEvaluator())
        {
            Assert.True(e.EvaluateCell(tupleRow, out EvalCell cell, out _));
            Assert.True(cell.IsGuid);
        }

        // (d) ExtendedDateTime tag -> chronological comparison + Year() + EvaluateCell preserves IsExtendedDateTime.
        using (ExpressionEvaluator e = ExpressionProgram.Compile("Year(tc_dt2)", slotSchema, QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.Evaluate(tupleRow), e.LastFailure?.ToString());
            Assert.Equal(2026, (short)e.Value.Int64);
        }
        using (ExpressionEvaluator e = ExpressionProgram.Compile("tc_dt2", slotSchema, QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.EvaluateCell(tupleRow, out EvalCell cell, out _));
            Assert.True(cell.IsExtendedDateTime);
        }

        // (e) ByteLiteral tag -> VarType = 8, TypeName = "String", EvaluateCell preserves IsByteLiteral.
        using (ExpressionEvaluator e = ExpressionProgram.Compile("VarType(tc_hex)", slotSchema, QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.Evaluate(tupleRow), e.LastFailure?.ToString());
            Assert.Equal(8, (int)e.Value.Int64);
        }
        using (ExpressionEvaluator e = ExpressionProgram.Compile("TypeName(tc_hex)", slotSchema, QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.Evaluate(tupleRow), e.LastFailure?.ToString());
            Assert.Equal("String", Bstrs.Chars(e.Value.Pointer).ToString());
        }
        using (ExpressionEvaluator e = ExpressionProgram.Compile("0x0102", new EmptySchema(), QueryContext, out _)!.CreateEvaluator())
        {
            Assert.True(e.EvaluateCell(EmptyRow.Instance, out EvalCell cell, out _));
            Assert.True(cell.IsByteLiteral);
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), cell.Value.Vt);
            Assert.NotEqual((nint)0, cell.Value.Pointer);
            Assert.Equal(1, e.SafeArrayMaterializations);
        }
    }

    [Fact]
    public unsafe void Perf8_DateTime2_and_Binary_filters_allocate_zero_SafeArrays_and_materialize_only_on_escape()
    {
        TableDefinition table = BuildPerf8Table(out ColumnDescriptor idCol, out ColumnDescriptor dt2Col, out ColumnDescriptor binCol, out ColumnDescriptor oleCol);
        var schema = new ExpressionSchema(table);
        using var cursor = new SyntheticCursor(table);
        var row = new SingleCursorRow(cursor);

        // Prepare 120 rows: mix of distinct DATETIME2 timestamps, Nulls, 0-byte Binary, and multi-byte LongBinary.
        const int rowCount = 120;
        byte[]?[] dt2Payloads = new byte[rowCount][];
        byte[]?[] binPayloads = new byte[rowCount][];
        byte[]?[] olePayloads = new byte[rowCount][];
        int expectedEq = 0;
        int expectedLt = 0;
        int expectedGt = 0;
        int expectedBetween = 0;
        int expectedDt2Null = 0;
        int expectedBinNull = 0;

        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-06-15 12:30:45.1234567", out ExtendedDateTimeValue targetDt2));
        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-06-01 00:00:00", out ExtendedDateTimeValue lowDt2));
        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-06-30 23:59:59", out ExtendedDateTimeValue highDt2));

        for (int i = 0; i < rowCount; i++)
        {
            if (i % 10 == 0)
            {
                dt2Payloads[i] = null;
                expectedDt2Null++;
            }
            else if (i == 15 || i == 75)
            {
                dt2Payloads[i] = ExtendedDateTimeCodec.Encode(targetDt2, ExtendedDateTimeWriteMode.SqlInsert);
                expectedEq++;
                expectedBetween++;
            }
            else
            {
                int dayOffset = (i % 90) - 45;
                var candidate = new ExtendedDateTimeValue(targetDt2.Days + dayOffset, (i * 1_000_000L) % ExtendedDateTimeValue.TicksPerDay);
                dt2Payloads[i] = ExtendedDateTimeCodec.Encode(candidate, ExtendedDateTimeWriteMode.SqlInsert);
                int cmp = candidate.CompareTo(targetDt2);
                if (cmp < 0)
                {
                    expectedLt++;
                }
                else if (cmp > 0)
                {
                    expectedGt++;
                }
                if (candidate.CompareTo(lowDt2) >= 0 && candidate.CompareTo(highDt2) <= 0)
                {
                    expectedBetween++;
                }
            }

            if (i % 4 == 0)
            {
                binPayloads[i] = null;
                expectedBinNull++;
            }
            else if (i % 4 == 1)
            {
                binPayloads[i] = []; // non-Null 0-byte Binary
            }
            else
            {
                binPayloads[i] = [(byte)(i & 0xFF), (byte)((i + 1) & 0xFF), 0xAA];
            }

            olePayloads[i] = i % 5 == 0 ? null : new byte[(i % 17) + 1];
        }

        void SetRow(int i)
        {
            cursor.Set(idCol.Ordinal, new NativeValue(NativeKind.Long) { Integer = i, Bits = (ulong)(uint)i });
            cursor.Set(dt2Col.Ordinal, dt2Payloads[i] is { } d ? new NativeValue(NativeKind.ExtendedDateTime) { Bytes = d } : NativeValue.Null);
            cursor.Set(binCol.Ordinal, binPayloads[i] is { } b ? new NativeValue(NativeKind.Binary) { Bytes = b } : NativeValue.Null);
            cursor.Set(oleCol.Ordinal, olePayloads[i] is { } o ? new NativeValue(NativeKind.LongBinary) { Bytes = o } : NativeValue.Null);
        }

        int RunPredicateAndAssertZeroSafeArrays(string expression)
        {
            ExpressionProgram? prog = ExpressionProgram.Compile(expression, schema, QueryContext, out ExpressionFailure? bindFail);
            Assert.Null(bindFail);
            Assert.NotNull(prog);
            using ExpressionEvaluator eval = prog!.CreateEvaluator();
            int matches = 0;
            for (int i = 0; i < rowCount; i++)
            {
                SetRow(i);
                RowTest verdict = eval.Test(cursor);
                Assert.NotEqual(RowTest.Failed, verdict);
                if (verdict == RowTest.Match)
                {
                    matches++;
                }
            }
            Assert.Equal(0, eval.SafeArrayMaterializations);
            return matches;
        }

        Assert.Equal(expectedEq, RunPredicateAndAssertZeroSafeArrays("D = '2026-06-15 12:30:45.1234567'"));
        Assert.Equal(expectedLt, RunPredicateAndAssertZeroSafeArrays("D < '2026-06-15 12:30:45.1234567'"));
        Assert.Equal(expectedGt, RunPredicateAndAssertZeroSafeArrays("D > '2026-06-15 12:30:45.1234567'"));
        Assert.Equal(expectedBetween, RunPredicateAndAssertZeroSafeArrays("D BETWEEN '2026-06-01 00:00:00' AND '2026-06-30 23:59:59'"));
        Assert.Equal(expectedDt2Null, RunPredicateAndAssertZeroSafeArrays("D IS NULL"));
        Assert.Equal(expectedBinNull, RunPredicateAndAssertZeroSafeArrays("B IS NULL"));

        // Year(D) and LenB(LB) also execute with ZERO SAFEARRAY allocations!
        using (ExpressionEvaluator yearEval = ExpressionProgram.Compile("Year(D)", schema, QueryContext, out _)!.CreateEvaluator())
        {
            for (int i = 0; i < rowCount; i++)
            {
                SetRow(i);
                Assert.True(yearEval.Evaluate(row), yearEval.LastFailure?.ToString());
                if (dt2Payloads[i] is null)
                {
                    Assert.Equal((ushort)VarType.Null, yearEval.Value.Vt);
                }
                else
                {
                    Assert.Equal(2026, (short)yearEval.Value.Int64);
                }
            }
            Assert.Equal(0, yearEval.SafeArrayMaterializations);
        }

        using (ExpressionEvaluator lenBEval = ExpressionProgram.Compile("LenB(LB)", schema, QueryContext, out _)!.CreateEvaluator())
        {
            for (int i = 0; i < rowCount; i++)
            {
                SetRow(i);
                Assert.True(lenBEval.Evaluate(row), lenBEval.LastFailure?.ToString());
                if (olePayloads[i] is null)
                {
                    Assert.Equal((ushort)VarType.Null, lenBEval.Value.Vt);
                }
                else
                {
                    Assert.Equal(olePayloads[i]!.Length, (int)lenBEval.Value.Int64);
                }
            }
            Assert.Equal(0, lenBEval.SafeArrayMaterializations);
        }

        // Escaping Evaluate / EvaluateCell materializes a valid owned VT_ARRAY|VT_UI1 SAFEARRAY (including 0-byte Binary)
        // and releases it cleanly on next row and Dispose().
        using (ExpressionEvaluator dt2Escape = ExpressionProgram.Compile("D", schema, QueryContext, out _)!.CreateEvaluator())
        {
            SetRow(15); // non-Null targetDt2
            Assert.True(dt2Escape.EvaluateCell(row, out EvalCell cell, out ExpressionFailure? f), f?.ToString());
            Assert.Equal(1, dt2Escape.SafeArrayMaterializations);
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), cell.Value.Vt);
            Assert.NotEqual((nint)0, cell.Value.Pointer);
            Assert.True(cell.IsExtendedDateTime);
            Assert.True(cell.IsStoredField);
            ReadOnlySpan<byte> escapedBytes = new(SafeArrays.ElementPointer(cell.Value.Pointer, 0), ExtendedDateTimeCodec.PayloadBytes);
            Assert.True(ExtendedDateTimeCodec.TryDecode(escapedBytes, out ExtendedDateTimeValue decoded));
            Assert.Equal(targetDt2, decoded);

            SetRow(0); // Null row releases prior SAFEARRAY and materializes nothing new.
            Assert.True(dt2Escape.EvaluateCell(row, out EvalCell nullCell, out _));
            Assert.Equal((ushort)VarType.Null, nullCell.Value.Vt);
            Assert.Equal(1, dt2Escape.SafeArrayMaterializations);
        }

        using (ExpressionEvaluator binEscape = ExpressionProgram.Bind(new SyntaxNode { Kind = SyntaxKind.Name, Text = "B" }, schema, QueryContext, allowBareBinary: true, out _)!.CreateEvaluator())
        {
            SetRow(1); // 0-byte non-Null Binary
            Assert.True(binEscape.EvaluateCell(row, out EvalCell emptyBin, out ExpressionFailure? f), f?.ToString());
            Assert.Equal(1, binEscape.SafeArrayMaterializations);
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), emptyBin.Value.Vt);
            Assert.NotEqual((nint)0, emptyBin.Value.Pointer);
            (int Lower, int Count)[] shape = SafeArrays.Shape(emptyBin.Value.Pointer);
            (int lower, int count) = Assert.Single(shape, static _ => true);
            Assert.Equal(0, lower);
            Assert.Equal(0, count);

            SetRow(2); // 3-byte Binary
            Assert.True(binEscape.EvaluateCell(row, out EvalCell binCell, out _));
            Assert.Equal(2, binEscape.SafeArrayMaterializations);
            byte[] actual = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(binCell.Value.Pointer, 0), 3).ToArray();
            Assert.Equal(binPayloads[2], actual);
        }
    }

    [Fact]
    public unsafe void LoadConstant_preserves_byte_array_ConstantEntry_and_FromBstrBytes_defensively_copies()
    {
        // Finding #3: ConstantEntry.FromVariant for 1D VT_UI1 SAFEARRAY (both non-empty and 0-byte) must load via
        // borrowed scratch in Op.LoadConstant and materialize a valid VT_ARRAY|VT_UI1 on EvaluateCell escape.
        byte[] expected = [0xCA, 0xFE, 0xBA, 0xBE];
        ConstantEntry arrayEntry;
        using (OwnedVariant owned = CreateByteArrayVariant(expected))
        {
            arrayEntry = ConstantEntry.FromVariant(*owned.Pointer, ColumnSemanticFlags.ByteLiteral);
        }
        ExpressionProgram arrayProgram = ExpressionProgram.FromConstant(arrayEntry, QueryContext);
        using (ExpressionEvaluator eval = arrayProgram.CreateEvaluator())
        {
            Assert.True(eval.EvaluateCell(EmptyRow.Instance, out EvalCell cell, out ExpressionFailure? fail), fail?.ToString());
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), cell.Value.Vt);
            Assert.NotEqual((nint)0, cell.Value.Pointer);
            Assert.True(cell.IsByteLiteral);
            Assert.Equal(1, eval.SafeArrayMaterializations);
            byte[] actual = new ReadOnlySpan<byte>(SafeArrays.ElementPointer(cell.Value.Pointer, 0), expected.Length).ToArray();
            Assert.Equal(expected, actual);
        }

        ConstantEntry emptyArrayEntry;
        using (OwnedVariant emptyOwned = CreateByteArrayVariant([]))
        {
            emptyArrayEntry = ConstantEntry.FromVariant(*emptyOwned.Pointer);
        }
        ExpressionProgram emptyProgram = ExpressionProgram.FromConstant(emptyArrayEntry, QueryContext);
        using (ExpressionEvaluator eval = emptyProgram.CreateEvaluator())
        {
            Assert.True(eval.EvaluateCell(EmptyRow.Instance, out EvalCell cell, out ExpressionFailure? fail), fail?.ToString());
            Assert.Equal((ushort)(VarType.Array | VarType.UI1), cell.Value.Vt);
            Assert.NotEqual((nint)0, cell.Value.Pointer);
            (int lower, int count) = Assert.Single(SafeArrays.Shape(cell.Value.Pointer), static _ => true);
            Assert.Equal(0, lower);
            Assert.Equal(0, count);
            Assert.Equal(1, eval.SafeArrayMaterializations);
        }

        // Minor #8: ConstantEntry.FromBstrBytes(ReadOnlyMemory<byte>) defensively copies backing buffer.
        byte[] mutableBacking = [0x41, 0x00, 0x42];
        ConstantEntry copied = ConstantEntry.FromBstrBytes(mutableBacking.AsMemory());
        mutableBacking[0] = 0xFF;
        mutableBacking[2] = 0xEE;
        Assert.Equal(new byte[] { 0x41, 0x00, 0x42 }, copied.Bytes.ToArray());
    }

    [Theory]
    [InlineData("Format(0x0102)")]
    [InlineData("FormatNumber(0x0102)")]
    [InlineData("FormatDateTime(0x0102)")]
    public void Format_functions_materialize_borrowed_byte_literals_before_entering_ScalarFormat(string expression)
    {
        // Finding #4: 0x0102 (Op.LoadBytes -> HasBorrowedBytes) must be materialized into a valid SAFEARRAY before
        // entering ScalarFormat.Format/FormatNumber/FormatDateTime, never passing Pointer == 0 to oleaut32!VarFormat*.
        ExpressionProgram? program = ExpressionProgram.Compile(expression, new EmptySchema(), QueryContext, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(program);

        using ExpressionEvaluator eval = program!.CreateEvaluator();
        _ = eval.Evaluate(EmptyRow.Instance);
        Assert.Equal(1, eval.SafeArrayMaterializations);
    }

    [Fact]
    public void SimpleFieldEquality_matchers_do_not_cross_match_unrelated_explicit_slot_arenas()
    {
        // Finding #5: overlapping legacy slot index 0 on TupleColumn, GroupSlot, Param, and Outer must only match
        // their respective explicit opcodes (Op.LoadOuter / Op.LoadParam) or Op.LoadLegacySlot.
        TableDefinition table = BuildPerf8Table(out _, out _, out _, out _);
        var schema = new ArenaTestSchema(
            new Dictionary<string, SlotBinding>(StringComparer.OrdinalIgnoreCase)
            {
                ["tc0"] = new(0, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0),
                ["g0"] = new(0, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.GroupSlot, ArenaIndex: 0),
                ["p0"] = new(0, VarType.I4, StaticType.Value, OperandOrigin.Parameter, IsDeclaredParameter: true, Arena: SlotArenaKind.Param, ArenaIndex: 0),
                ["o0"] = new(0, VarType.I4, StaticType.Value, OperandOrigin.Derived, IsOuterCorrelated: true, Arena: SlotArenaKind.Outer, ArenaIndex: 0),
                ["leg0"] = new(0, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.LegacySlot, ArenaIndex: -1),
            },
            table);

        ExpressionProgram eqTc = ExpressionProgram.Compile("ID = tc0", schema, QueryContext, out _)!;
        ExpressionProgram eqGrp = ExpressionProgram.Compile("ID = g0", schema, QueryContext, out _)!;
        ExpressionProgram eqParam = ExpressionProgram.Compile("ID = p0", schema, QueryContext, out _)!;
        ExpressionProgram eqOuter = ExpressionProgram.Compile("ID = o0", schema, QueryContext, out _)!;
        ExpressionProgram eqLegacy = ExpressionProgram.Compile("ID = leg0", schema, QueryContext, out _)!;

        Assert.False(eqTc.TryGetSimpleFieldOuterEquality(0, 10, out _, out _, out _));
        Assert.False(eqGrp.TryGetSimpleFieldOuterEquality(0, 10, out _, out _, out _));
        Assert.False(eqParam.TryGetSimpleFieldOuterEquality(0, 10, out _, out _, out _));
        Assert.True(eqOuter.TryGetSimpleFieldOuterEquality(100, 110, out _, out int outerIdx, out _));
        Assert.Equal(0, outerIdx);
        Assert.True(eqLegacy.TryGetSimpleFieldOuterEquality(0, 10, out _, out int legacyOuterIdx, out _));
        Assert.Equal(0, legacyOuterIdx);

        Assert.False(eqTc.TryGetSimpleFieldConstantOrParamEquality(0, 10, out _, out _, out _, out _, out _));
        Assert.False(eqGrp.TryGetSimpleFieldConstantOrParamEquality(0, 10, out _, out _, out _, out _, out _));
        Assert.False(eqOuter.TryGetSimpleFieldConstantOrParamEquality(0, 10, out _, out _, out _, out _, out _));
        Assert.True(eqParam.TryGetSimpleFieldConstantOrParamEquality(100, 110, out _, out _, out int paramIdx, out bool isConst, out _));
        Assert.False(isConst);
        Assert.Equal(0, paramIdx);
        Assert.True(eqLegacy.TryGetSimpleFieldConstantOrParamEquality(0, 10, out _, out _, out int legacyParamIdx, out bool legacyConst, out _));
        Assert.False(legacyConst);
        Assert.Equal(0, legacyParamIdx);
    }

    [Fact]
    public void TupleRow_clears_Guid_flag_on_Null_or_Empty_while_preserving_ExtendedDateTime_flag_on_Null()
    {
        // Finding #6: EvalRow FixedFlags carry Guid/ExtendedDateTime uniformly per column; on VT_NULL/VT_EMPTY,
        // ValueIsGuid must be cleared while ValueIsExtendedDateTime stays true (matching LoadField / LoadLegacySlot).
        var tupleSchema = new TupleSchema(
        [
            new TupleColumnDescriptor("G", VarType.Bstr, FieldType: 15, FixedFlags: ColumnSemanticFlags.Guid),
            new TupleColumnDescriptor("D", VarType.Array | VarType.UI1, FieldType: 26, FixedFlags: ColumnSemanticFlags.ExtendedDateTime),
        ]);
        NativeVariant[] nullValues =
        [
            new NativeVariant { Vt = (ushort)VarType.Null },
            new NativeVariant { Vt = (ushort)VarType.Null },
        ];
        var evalRow = new EvalRow(tupleSchema, nullValues);
        Assert.True(evalRow[0].IsGuid);
        Assert.True(evalRow[1].IsExtendedDateTime);

        var slotSchema = new ArenaTestSchema(
            new Dictionary<string, SlotBinding>(StringComparer.OrdinalIgnoreCase)
            {
                ["G"] = new(0, VarType.Bstr, StaticType.Value, OperandOrigin.Derived, IsGuid: true, AllowBareGuid: true, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0),
                ["D"] = new(1, VarType.Array | VarType.UI1, StaticType.Value, OperandOrigin.Derived, IsExtendedDateTime: true, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 1),
            });

        var row = new TupleRowStub(tupleCols: [evalRow[0], evalRow[1]]);

        ExpressionProgram guidProg = ExpressionProgram.Bind(new SyntaxNode { Kind = SyntaxKind.Name, Text = "G" }, slotSchema, QueryContext, allowBareBinary: false, out _, allowBareGuid: true)!;
        using (ExpressionEvaluator e = guidProg.CreateEvaluator())
        {
            Assert.True(e.EvaluateCell(row, out EvalCell cell, out ExpressionFailure? f), f?.ToString());
            Assert.Equal((ushort)VarType.Null, cell.Value.Vt);
            Assert.False(cell.IsGuid);
            Assert.False(e.ValueIsGuid);
        }

        // VT_EMPTY also clears Guid flag.
        row.SetTupleColumn(0, EvalCell.Of(default, ColumnSemanticFlags.Guid));
        using (ExpressionEvaluator e = guidProg.CreateEvaluator())
        {
            Assert.True(e.EvaluateCell(row, out EvalCell cell, out ExpressionFailure? f), f?.ToString());
            Assert.Equal((ushort)VarType.Empty, cell.Value.Vt);
            Assert.False(cell.IsGuid);
            Assert.False(e.ValueIsGuid);
        }

        ExpressionProgram dt2Prog = ExpressionProgram.Compile("D", slotSchema, QueryContext, out _)!;
        using (ExpressionEvaluator e = dt2Prog.CreateEvaluator())
        {
            Assert.True(e.EvaluateCell(row, out EvalCell cell, out ExpressionFailure? f), f?.ToString());
            Assert.Equal((ushort)VarType.Null, cell.Value.Vt);
            Assert.True(cell.IsExtendedDateTime);
            Assert.True(e.ValueIsExtendedDateTime);
        }
    }

    [Fact]
    public unsafe void DagCse_StoreTemp_LoadTemp_preserves_odd_byte_BSTRs_and_zero_SafeArray_DateTime2_scratch()
    {
        // 1. Shared pure AST node (Unary CVar over an odd-byte 3-byte BSTR slot) -> Builder emits StoreTemp + LoadTemp;
        //    StoreTempSlot must preserve the exact odd byte length (3 + 3 = 6) rather than truncating to UTF-16 chars.
        var oddSchema = new ArenaTestSchema(
            new Dictionary<string, SlotBinding>(StringComparer.OrdinalIgnoreCase)
            {
                ["odd_s"] = new(0, VarType.Bstr, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0),
            });

        var sharedOddNode = new SyntaxNode
        {
            Kind = SyntaxKind.Unary,
            Operation = ScalarOperation.CVar,
            Left = new SyntaxNode { Kind = SyntaxKind.Name, Text = "odd_s", Offset = 0 },
            Offset = 0,
        };
        var oddDagRoot = new SyntaxNode
        {
            Kind = SyntaxKind.Binary,
            Operation = ScalarOperation.Add,
            Left = new SyntaxNode { Kind = SyntaxKind.Call, Text = "LenB", Items = [sharedOddNode], Offset = 0 },
            Right = new SyntaxNode { Kind = SyntaxKind.Call, Text = "LenB", Items = [sharedOddNode], Offset = 10 },
            Offset = 5,
        };
        ExpressionProgram? oddDagProg = ExpressionProgram.Bind(oddDagRoot, oddSchema, QueryContext, out ExpressionFailure? oddFail);
        Assert.Null(oddFail);
        Assert.NotNull(oddDagProg);
        Assert.True(oddDagProg!.TempCount >= 1);

        using OwnedVariant oddBstr = OwnedVariant.FromBstrBytes([0x41, 0x00, 0x42]);
        var oddRow = new TupleRowStub(tupleCols: [EvalCell.Of(*oddBstr.Pointer)]);
        using (ExpressionEvaluator eval = oddDagProg.CreateEvaluator())
        {
            Assert.True(eval.Evaluate(oddRow), eval.LastFailure?.ToString());
            Assert.Equal(6, (int)eval.Value.Int64);
        }

        // 2. Shared AST node referencing a stored DATETIME2 column in (D >= low) AND (D <= high) -> StoreTemp + LoadTemp
        //    must keep borrowed scratch bytes with ZERO SAFEARRAY allocations.
        TableDefinition table = BuildPerf8Table(out _, out ColumnDescriptor dt2Col, out _, out _);
        var tableSchema = new ExpressionSchema(table);
        using var cursor = new SyntheticCursor(table);
        Assert.True(ExtendedDateTimeCodec.TryParseText("2026-06-15 12:00:00", out ExtendedDateTimeValue midDt2));
        cursor.Set(dt2Col.Ordinal, new NativeValue(NativeKind.ExtendedDateTime) { Bytes = ExtendedDateTimeCodec.Encode(midDt2, ExtendedDateTimeWriteMode.SqlInsert) });

        var sharedDt2Node = new SyntaxNode { Kind = SyntaxKind.Name, Text = "D", Offset = 0 };
        nint lowBstr = Bstrs.FromUnits("2026-06-01 00:00:00".Length, "2026-06-01 00:00:00", static (dst, s) => s.AsSpan().CopyTo(dst));
        nint highBstr = Bstrs.FromUnits("2026-06-30 23:59:59".Length, "2026-06-30 23:59:59", static (dst, s) => s.AsSpan().CopyTo(dst));
        ExpressionProgram? dt2DagProg;
        try
        {
            var dt2DagRoot = new SyntaxNode
            {
                Kind = SyntaxKind.Binary,
                Operation = ScalarOperation.And,
                Left = new SyntaxNode
                {
                    Kind = SyntaxKind.Binary,
                    Operation = ScalarOperation.GreaterOrEqual,
                    Left = sharedDt2Node,
                    Right = new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Text, Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = lowBstr }, Text = "2026-06-01 00:00:00" },
                },
                Right = new SyntaxNode
                {
                    Kind = SyntaxKind.Binary,
                    Operation = ScalarOperation.LessOrEqual,
                    Left = sharedDt2Node,
                    Right = new SyntaxNode { Kind = SyntaxKind.Literal, Literal = LiteralKind.Text, Value = new NativeVariant { Vt = (ushort)VarType.Bstr, Pointer = highBstr }, Text = "2026-06-30 23:59:59" },
                },
            };
            dt2DagProg = ExpressionProgram.Bind(dt2DagRoot, tableSchema, QueryContext, out ExpressionFailure? dt2Fail);
            Assert.Null(dt2Fail);
            Assert.NotNull(dt2DagProg);
            Assert.True(dt2DagProg!.TempCount >= 1);
        }
        finally
        {
            Bstrs.Free(lowBstr);
            Bstrs.Free(highBstr);
        }

        using (ExpressionEvaluator eval = dt2DagProg!.CreateEvaluator())
        {
            for (int i = 0; i < 20; i++)
            {
                Assert.Equal(RowTest.Match, eval.Test(cursor));
            }
            Assert.Equal(0, eval.SafeArrayMaterializations);
        }
    }

    [Fact]
    public async Task Shared_ExpressionProgram_with_host_function_supports_concurrent_evaluators_and_idempotent_ReleaseHostFunctions()
    {
        // Finding #2: concurrent evaluators share one ExpressionProgram with bound host functions; non-owning
        // BoundExpression(program) does not release shared host leases; explicit ReleaseHostFunctions() tears down
        // the program's retained host lease idempotently.
        using var registry = new HostFunctionRegistry();
        var invoker = new CountingHostInvoker("WaveR4.Host", static req =>
        {
            int arg = (int)req.Arguments[0].ReadBorrowedVariant().Int64;
            return HostInvokeOutcome.Success(OwnedVariant.FromInt32(arg + 100));
        });
        const string cap = "dna.host.waver4.add100";
        registry.Register(new FunctionRegistration
        {
            CanonicalName = "HostAdd100",
            ProviderIdentity = "WaveR4.Host",
            SemanticFamily = FunctionSemanticFamily.OptInDnaHost,
            ArgumentContracts = [ArgumentContract.ByValTyped("x", 0, VarType.I4)],
            PolicyCapabilityIdentity = cap,
            InvokerOwner = invoker,
        });
        Assert.Equal(1, invoker.ActiveRetains);

        var publisher = new SandboxPolicyPublisher(SandboxPolicy.CreateOptInDnaHost([cap]));
        var hostCtx = ExpressionHostContext.OptInDnaHost(registry, publisher);
        var schema = new ArenaTestSchema(
            new Dictionary<string, SlotBinding>(StringComparer.OrdinalIgnoreCase)
            {
                ["x"] = new(0, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0),
            });

        ExpressionProgram? program = ExpressionProgram.Compile("HostAdd100([x])", schema, QueryContext, hostCtx, out ExpressionFailure? bindFail);
        Assert.Null(bindFail);
        Assert.NotNull(program);
        Assert.Equal(1, invoker.ActiveRetains); // RetainedInvokerHandle holds 1 foreign retain shared by registry + program

        // Wrapping an existing shared ExpressionProgram in BoundExpression must NOT release its host leases on Dispose.
        using (var nonOwningShim = new BoundExpression(program!))
        {
            var shimRow = new TupleRowStub(tupleCols: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 5 })]);
            Assert.True(nonOwningShim.Evaluate(shimRow), nonOwningShim.LastFailure?.ToString());
            Assert.Equal(105, (int)nonOwningShim.Value.Int64);
        }
        Assert.Equal(1, invoker.ActiveRetains);

        // 4 concurrent evaluators invoking the shared host function concurrently.
        Task[] tasks = new Task[4];
        for (int worker = 0; worker < tasks.Length; worker++)
        {
            int workerId = worker;
            tasks[worker] = Task.Run(() =>
            {
                using ExpressionEvaluator eval = program!.CreateEvaluator();
                var row = new TupleRowStub(tupleCols: [EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 0 })]);
                for (int i = 0; i < 100; i++)
                {
                    int x = (workerId * 1000) + i;
                    row.SetTupleColumn(0, EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)x }));
                    Assert.True(eval.Evaluate(row), eval.LastFailure?.ToString());
                    Assert.Equal(x + 100, (int)eval.Value.Int64);
                }
            });
        }
        await Task.WhenAll(tasks);
        Assert.Equal(401, invoker.InvokeCount);
        Assert.Equal(1, invoker.ActiveRetains);

        // Unregistering/disposing the registry keeps the retained host owner alive while program holds its lease,
        // and explicit ReleaseHostFunctions() releases the final owner reference idempotently.
        Assert.True(registry.Unregister("HostAdd100"));
        Assert.Equal(1, invoker.ActiveRetains);

        Assert.Null(program!.ReleaseHostFunctions());
        Assert.Equal(0, invoker.ActiveRetains);
        Assert.Null(program.ReleaseHostFunctions());
        Assert.Equal(0, invoker.ActiveRetains);
    }

    private sealed class CountingHostInvoker(string provider, Func<HostInvokeRequest, HostInvokeOutcome> handler) : IHostInvokerOwner
    {
        private int _active;
        private int _invokes;

        public int ActiveRetains => Volatile.Read(ref _active);

        public int InvokeCount => Volatile.Read(ref _invokes);

        public string ProviderIdentity => provider;

        public long ProviderIncarnation => 1;

        public HostApartmentContext ApartmentContext => HostApartmentContext.Portable;

        public IHostInvokerOwner Retain()
        {
            Interlocked.Increment(ref _active);
            return new RetainedChild(this);
        }

        public HostInvokeOutcome Invoke(HostInvokeRequest request)
        {
            Interlocked.Increment(ref _invokes);
            return handler(request);
        }

        public void Dispose() { }

        private sealed class RetainedChild(CountingHostInvoker parent) : IHostInvokerOwner
        {
            private int _disposed;

            public string ProviderIdentity => parent.ProviderIdentity;

            public long ProviderIncarnation => parent.ProviderIncarnation;

            public HostApartmentContext ApartmentContext => parent.ApartmentContext;

            public IHostInvokerOwner Retain() => parent.Retain();

            public HostInvokeOutcome Invoke(HostInvokeRequest request) => parent.Invoke(request);

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Decrement(ref parent._active);
                }
            }
        }
    }

    private static unsafe NativeVariant ReadVariant(OwnedVariant owned) => *owned.Pointer;

    private static unsafe OwnedVariant CreateByteArrayVariant(ReadOnlySpan<byte> bytes)
    {
        nint psa = SafeArrays.Create(VarType.UI1, (0, bytes.Length));
        if (bytes.Length > 0)
        {
            bytes.CopyTo(new Span<byte>(SafeArrays.ElementPointer(psa, 0), bytes.Length));
        }
        return OwnedVariant.TakeArray(psa, VarType.UI1);
    }

    private static TableDefinition BuildPerf8Table(
        out ColumnDescriptor idCol,
        out ColumnDescriptor dt2Col,
        out ColumnDescriptor binCol,
        out ColumnDescriptor oleCol)
    {
        idCol = new ColumnDescriptor { Ordinal = 0, Name = "ID", TypeCode = NativeTypes.Long, PhysicalNumber = 0, VariableIndex = 0, ColumnId = 0, TypeInfo = 0, Flags = 0x03, ExtendedFlags = 0, FixedOffset = 0, IsFixed = true, Length = 4 };
        dt2Col = new ColumnDescriptor { Ordinal = 1, Name = "D", TypeCode = NativeTypes.ExtendedDateTime, PhysicalNumber = 1, VariableIndex = 0, ColumnId = 1, TypeInfo = 0, Flags = 0x03, ExtendedFlags = 0, FixedOffset = 4, IsFixed = true, Length = 42 };
        binCol = new ColumnDescriptor { Ordinal = 2, Name = "B", TypeCode = NativeTypes.Binary, PhysicalNumber = 2, VariableIndex = 0, ColumnId = 2, TypeInfo = 0, Flags = 0x02, ExtendedFlags = 0, FixedOffset = 0, IsFixed = false, Length = 50 };
        oleCol = new ColumnDescriptor { Ordinal = 3, Name = "LB", TypeCode = NativeTypes.Ole, PhysicalNumber = 3, VariableIndex = 1, ColumnId = 3, TypeInfo = 0, Flags = 0x02, ExtendedFlags = 0, FixedOffset = 0, IsFixed = false, Length = 0 };
        ColumnDescriptor[] cols = [idCol, dt2Col, binCol, oleCol];
        return new TableDefinition
        {
            FirstPage = 10,
            Segments = [],
            RowCount = 0,
            TableType = 0x4E,
            MaxColumns = cols.Length,
            VariableColumns = 2,
            ColumnCount = cols.Length,
            LogicalIndexCount = 0,
            RealIndexCount = 0,
            OwnedMap = default,
            FreeMap = default,
            Columns = cols,
        };
    }

    private sealed class EmptySchema : ExpressionSchema
    {
        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3070, ExpressionMessages.UnknownName(name)) with { Subject = name };
            return null;
        }
    }

    private sealed class EmptyRow : IExpressionRow
    {
        public static readonly EmptyRow Instance = new();
        public IRecordCursor? Source(int source) => null;
        public NativeVariant Slot(int slot) => default;
    }

    private sealed class ArenaTestSchema : ExpressionSchema
    {
        private readonly Dictionary<string, SlotBinding> _slots;

        public ArenaTestSchema(Dictionary<string, SlotBinding> slots, TableDefinition? table = null)
            : base()
        {
            _slots = slots;
            _tableSchema = table is null ? null : new ExpressionSchema(table);
        }

        private readonly ExpressionSchema? _tableSchema;

        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && node.Text is { } name && _slots.TryGetValue(name, out SlotBinding binding)
                ? binding
                : null;

        public override ColumnBinding? Resolve(string name, out ExpressionFailure? failure)
        {
            if (_tableSchema is not null)
            {
                return _tableSchema.Resolve(name, out failure);
            }
            failure = ExpressionFailure.Ace(ExpressionPhase.Bind, 3070, ExpressionMessages.UnknownName(name)) with { Subject = name };
            return null;
        }
    }

    private sealed class DomainReentrantSchema : ExpressionSchema
    {
        public override SlotBinding? Substitute(SyntaxNode node) =>
            node.Kind == SyntaxKind.Name && string.Equals(node.Text, "x", StringComparison.OrdinalIgnoreCase)
                ? new SlotBinding(0, VarType.I4, StaticType.Value, OperandOrigin.Derived, Arena: SlotArenaKind.TupleColumn, ArenaIndex: 0)
                : null;
    }

    private sealed class ReentrantRow(ExpressionProgram sharedProgram, int xValue, int depth) : ITupleExpressionRow
    {
        public IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => new() { Vt = (ushort)VarType.I4, Int64 = (uint)xValue };

        public EvalCell TupleColumn(int index) =>
            EvalCell.Of(new NativeVariant { Vt = (ushort)VarType.I4, Int64 = (uint)xValue });

        public bool EvaluateDomain(DomainFunction function, ReadOnlySpan<NativeVariant> args, int site, out NativeVariant result, out ExpressionFailure? failure)
        {
            if (depth >= 2)
            {
                result = new NativeVariant { Vt = (ushort)VarType.I4, Int64 = 100 };
                failure = null;
                return true;
            }
            using ExpressionEvaluator nested = sharedProgram.CreateEvaluator();
            var nestedRow = new ReentrantRow(sharedProgram, xValue + 10, depth + 1);
            if (!nested.Evaluate(nestedRow))
            {
                result = default;
                failure = nested.LastFailure;
                return false;
            }
            result = nested.Value;
            failure = null;
            return true;
        }
    }

    private sealed class TupleRowStub(
        EvalCell[] tupleCols,
        EvalCell[]? @params = null,
        EvalCell[]? outers = null,
        EvalCell[]? complex = null,
        EvalCell[]? groups = null,
        Dictionary<int, NativeVariant>? legacySlots = null) : ITupleExpressionRow
    {
        private readonly EvalCell[] _tupleCols = tupleCols;
        private readonly EvalCell[] _params = @params ?? [];
        private readonly EvalCell[] _outers = outers ?? [];
        private readonly EvalCell[] _complex = complex ?? [];
        private readonly EvalCell[] _groups = groups ?? [];
        private readonly Dictionary<int, NativeVariant> _legacySlots = legacySlots ?? [];

        public void SetTupleColumn(int index, EvalCell cell) => _tupleCols[index] = cell;

        public IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => _legacySlots.GetValueOrDefault(slot);

        public EvalCell TupleColumn(int index) => _tupleCols[index];

        public EvalCell Param(int index) => _params[index];

        public EvalCell Outer(int index) => _outers[index];

        public EvalCell Complex(int index) => _complex[index];

        public EvalCell GroupSlot(int index) => _groups[index];
    }

    private sealed class LegacyOnlyRow(Dictionary<int, NativeVariant> slots) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => null;

        public NativeVariant Slot(int slot) => slots.GetValueOrDefault(slot);
    }

    private sealed class SingleCursorRow(IRecordCursor cursor) : IExpressionRow
    {
        public IRecordCursor? Source(int source) => cursor;

        public NativeVariant Slot(int slot) => default;
    }

    private sealed class SyntheticCursor(TableDefinition table) : IRecordCursor
    {
        private readonly NativeValue[] _values = [.. Enumerable.Repeat(NativeValue.Null, table.Columns.Count)];

        public void Set(int ordinal, NativeValue value) => _values[ordinal] = value;

        public TableDefinition Table => table;
        public bool Bof => false;
        public bool Eof => false;
        public bool NoMatch => false;
        public long RecordCount => 1;
        public MoveOutcome MoveFirst() => MoveOutcome.NotSupported;
        public MoveOutcome MoveLast() => MoveOutcome.NotSupported;
        public MoveOutcome MoveNext() => MoveOutcome.NotSupported;
        public MoveOutcome MovePrevious() => MoveOutcome.NotSupported;
        public MoveOutcome Move(long rows) => MoveOutcome.NotSupported;
        public byte[]? GetBookmark(out CursorFailure? failure) { failure = CursorFailure.NotObserved; return null; }
        public CursorFailure? SetBookmark(ReadOnlySpan<byte> bookmark) => CursorFailure.NotObserved;
        public FieldResult Read(ColumnDescriptor c) => FieldResult.Of(_values[c.Ordinal]);
        public TextFieldRead ReadText(ColumnDescriptor c)
        {
            NativeValue v = _values[c.Ordinal];
            if (v.Kind == NativeKind.Text && v.Text is { } text)
            {
                return new TextFieldRead(MemoryMarshal.AsBytes(text.AsSpan()), new TextShape(text.Length, Compressed: false, Failure: null));
            }
            return new TextFieldRead(Read(c));
        }
        public void Dispose() { }
    }
}
