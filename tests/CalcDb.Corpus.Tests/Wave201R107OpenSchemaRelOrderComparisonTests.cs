using System.Text;
using CalcDb.Evidence;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 201 Track 2c (<c>II-15 §12</c>, <c>R-CAT-1</c>, <c>R-SQL-2</c>,
/// <c>evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb</c> <c>193db78bf7.a1</c> calls 52, 178):
/// verifies <see cref="CallTraceComparison.GeneratedConstraintNamesNormalization"/> canonical ordering of contiguous
/// generated <c>Rel_&lt;8HEX&gt;_&lt;4HEX&gt;_&lt;4HEX&gt;</c> rows inside ADO <c>OpenSchema(27/8/10)</c> 2D
/// <c>SAFEARRAY</c> <c>GetRows</c> results while keeping explicitly named FK rows, named/unnamed boundaries,
/// unsorted <c>Rel_&lt;GUID&gt;</c> runs, column/count mismatches, multi-column <c>ORDINAL</c> swaps, non-OpenSchema
/// <c>GetRows</c>, and within-capture <c>Relations</c> vs <c>OpenSchema</c> identity mismatches strictly failing.
/// </summary>
public sealed class Wave201R107OpenSchemaRelOrderComparisonTests
{
    private const string CalcDbModule = "CalcDb.dll";
    private const string AdoRecordsetIid = "{00001556-0000-0010-8000-00AA006D2EA4}";

    private const string Q107RecordRelPath =
        "evidence/r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb/r-q107-ready-gate.ddl-fk-multi-unnamed-and-notnull-accdb-mdb.193db78bf7.a1.json";

    private static string RepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "CalcDb.slnx")))
            {
                return dir;
            }
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    private static CapturedValue Bstr(string text)
    {
        byte[] bytes = Encoding.Unicode.GetBytes(text);
        return new CapturedValue
        {
            Vt = 8,
            ByteLength = bytes.Length,
            Bytes = Convert.ToHexStringLower(bytes),
            Text = text,
        };
    }

    private static CapturedValue TextOnlyBstr(string text) => new()
    {
        Vt = 8,
        ByteLength = text.Length * 2,
        Text = text,
    };

    private static CapturedValue NullVal() => new() { Vt = 1 };

    private static CapturedValue DoubleVal(double d) => new()
    {
        Vt = 5,
        Bits = Convert.ToHexStringLower(BitConverter.GetBytes(d)),
        Display = d.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static Capture MakeCapture(string attemptDir, string? implementation, params CaptureEvent[] calls)
    {
        var events = new List<CaptureEvent>(calls)
        {
            new ModulesEvent
            {
                Seq = calls.Length + 1,
                ProgramPath = "99",
                Label = "end",
                Complete = true,
                BytesNeeded = 8,
                BytesProvided = 8,
                ModulePaths = implementation is null ? [] : [@"C:\deploy\" + CalcDbModule],
                Identities = [],
            },
        };
        return new Capture
        {
            AttemptId = (implementation ?? "ace") + ".a1",
            WorkerGeneration = 1,
            QuestionKey = "qk1-synthetic-openschema-rel",
            Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
                with
            { AttemptDirectory = attemptDir, Implementation = implementation },
            Events = events,
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
    }

    private static InvokeEvent OpenSchemaCall(int seq, string path, int schemaId, string bind, string id = "u13") =>
        new()
        {
            Seq = seq,
            ProgramPath = path,
            Target = "cn",
            Member = "OpenSchema",
            Flags = 1,
            Args = [new CapturedValue { Vt = 3, Integer = schemaId.ToString(System.Globalization.CultureInfo.InvariantCulture) }],
            InvokeHresult = "0x00000000",
            Bind = bind,
            Result = new CapturedValue { Vt = 9, Identity = id, TypeName = "_Recordset", TypeIid = AdoRecordsetIid },
        };

    private static InvokeEvent GetRowsCall(int seq, string path, string target, int colCount, params CapturedValue[][] rows)
    {
        var flat = new List<CapturedValue>(colCount * rows.Length);
        foreach (CapturedValue[] row in rows)
        {
            Assert.Equal(colCount, row.Length);
            flat.AddRange(row);
        }
        return new()
        {
            Seq = seq,
            ProgramPath = path,
            Target = target,
            Member = "GetRows",
            Flags = 1,
            Args = [new CapturedValue { Vt = 3, Integer = "50" }],
            InvokeHresult = "0x00000000",
            Result = new CapturedValue
            {
                Vt = 8204,
                Array = new ArrayValue(12, [new ArrayBound(0, colCount), new ArrayBound(0, rows.Length)])
                {
                    ElementOrder = "dim1-fastest",
                    Elements = flat,
                },
            },
        };
    }

    private static CapturedValue[] ForeignKeyRow(
        string pkTable,
        string pkCol,
        string fkTable,
        string fkCol,
        int ordinal,
        string pkName,
        string fkName,
        string updateRule = "NO ACTION",
        string deleteRule = "NO ACTION") =>
    [
        NullVal(),
        NullVal(),
        TextOnlyBstr(pkTable),
        TextOnlyBstr(pkCol),
        NullVal(),
        NullVal(),
        NullVal(),
        NullVal(),
        TextOnlyBstr(fkTable),
        TextOnlyBstr(fkCol),
        NullVal(),
        NullVal(),
        DoubleVal(ordinal),
        TextOnlyBstr(updateRule),
        TextOnlyBstr(deleteRule),
        TextOnlyBstr(pkName),
        TextOnlyBstr(fkName),
        NullVal(),
    ];

    private static CapturedValue[] KeyColumnUsageRow(string constraintName, string tableName, string columnName, int ordinal) =>
    [
        NullVal(),
        NullVal(),
        TextOnlyBstr(constraintName),
        NullVal(),
        NullVal(),
        TextOnlyBstr(tableName),
        TextOnlyBstr(columnName),
        NullVal(),
        NullVal(),
        DoubleVal(ordinal),
    ];

    private static CapturedValue[] TableConstraintRow(string constraintName, string tableName, string constraintType) =>
    [
        NullVal(),
        NullVal(),
        TextOnlyBstr(constraintName),
        NullVal(),
        NullVal(),
        TextOnlyBstr(tableName),
        TextOnlyBstr(constraintType),
        new CapturedValue { Vt = 11, Integer = "0" },
        new CapturedValue { Vt = 11, Integer = "0" },
        NullVal(),
    ];

    private static CapturedValue RewriteValue(CapturedValue val, IReadOnlyDictionary<string, string> replacements)
    {
        if (val.Vt == 8)
        {
            string? raw = val.Bytes is { } hex
                ? Encoding.Unicode.GetString(Convert.FromHexString(hex))
                : val.Text;
            if (raw is not null && replacements.TryGetValue(raw, out string? rep))
            {
                byte[] newBytes = Encoding.Unicode.GetBytes(rep);
                return val with
                {
                    ByteLength = newBytes.Length,
                    Bytes = val.Bytes is null ? null : Convert.ToHexStringLower(newBytes),
                    Text = val.Text is null ? null : rep,
                };
            }
        }
        if (val.Array is { Elements: { } elems } arr)
        {
            var next = new List<CapturedValue>(elems.Count);
            bool changed = false;
            foreach (CapturedValue e in elems)
            {
                CapturedValue u = RewriteValue(e, replacements);
                if (!ReferenceEquals(u, e))
                {
                    changed = true;
                }
                next.Add(u);
            }
            if (changed)
            {
                return val with { Array = arr with { Elements = next } };
            }
        }
        return val;
    }

    private static Capture BuildPermutedQ107Candidate(
        Capture oracle,
        IReadOnlyDictionary<string, string> replacements,
        int[] accdbTailOrder,
        int[] mdbTailOrder,
        Action<List<CaptureEvent>>? mutateAfter = null)
    {
        var events = new List<CaptureEvent>(oracle.Events.Count);
        foreach (CaptureEvent ev in oracle.Events)
        {
            if (ev is ModulesEvent m)
            {
                events.Add(m with { ModulePaths = [@"C:\deploy\" + CalcDbModule], Identities = [] });
                continue;
            }
            if (ev is InvokeEvent inv && inv.Result is not null)
            {
                events.Add(inv with { Result = RewriteValue(inv.Result, replacements) });
                continue;
            }
            events.Add(ev);
        }

        // Permute OpenSchema(27) GetRows rows 13..16 in call 52 (ACCDB) and call 178 (MDB).
        PermuteGetRowsTail(events, "52", 18, 13, accdbTailOrder);
        PermuteGetRowsTail(events, "178", 18, 13, mdbTailOrder);

        // Permute Database.Relations loop items 13..16 in call 63 (ACCDB) and call 189 (MDB).
        PermuteLoopTail(events, "63", 13, accdbTailOrder);
        PermuteLoopTail(events, "189", 13, mdbTailOrder);

        mutateAfter?.Invoke(events);
        return oracle with
        {
            AttemptId = "calcdb.a1",
            Environment = oracle.Environment with { Implementation = "calcdb" },
            Events = events,
        };

        static void PermuteGetRowsTail(List<CaptureEvent> evs, string programPath, int colCount, int tailStart, int[] tailOrder)
        {
            int idx = evs.FindIndex(e => e.ProgramPath == programPath);
            Assert.True(idx >= 0);
            var inv = (InvokeEvent)evs[idx];
            ArrayValue arr = inv.Result!.Array!;
            var elems = new List<CapturedValue>(arr.Elements!);
            var snapshot = new List<CapturedValue>(elems);
            for (int k = 0; k < tailOrder.Length; k++)
            {
                int srcRow = tailStart + tailOrder[k];
                int dstRow = tailStart + k;
                for (int c = 0; c < colCount; c++)
                {
                    elems[(dstRow * colCount) + c] = snapshot[(srcRow * colCount) + c];
                }
            }
            evs[idx] = inv with { Result = inv.Result with { Array = arr with { Elements = elems } } };
        }

        static void PermuteLoopTail(List<CaptureEvent> evs, string prefix, int tailStart, int[] tailOrder)
        {
            var blocks = new Dictionary<int, List<CaptureEvent>>();
            int spanStart = -1;
            int spanEnd = -1;
            for (int i = 0; i < evs.Count; i++)
            {
                string pp = evs[i].ProgramPath;
                if (!pp.StartsWith(prefix + "[", StringComparison.Ordinal))
                {
                    continue;
                }
                int close = pp.IndexOf(']', prefix.Length + 1);
                if (close < 0)
                {
                    continue;
                }
                int itemIdx = int.Parse(pp.AsSpan(prefix.Length + 1, close - prefix.Length - 1), System.Globalization.CultureInfo.InvariantCulture);
                if (itemIdx < tailStart)
                {
                    continue;
                }
                if (spanStart < 0)
                {
                    spanStart = i;
                }
                spanEnd = i + 1;
                if (!blocks.TryGetValue(itemIdx, out List<CaptureEvent>? list))
                {
                    blocks[itemIdx] = list = [];
                }
                list.Add(evs[i]);
            }
            Assert.True(spanStart >= 0 && blocks.Count == tailOrder.Length);
            int[] origSeqs = [.. evs.GetRange(spanStart, spanEnd - spanStart).Select(e => e.Seq)];
            var rebuilt = new List<CaptureEvent>(origSeqs.Length);
            int seqPos = 0;
            for (int k = 0; k < tailOrder.Length; k++)
            {
                int oldIdx = tailStart + tailOrder[k];
                int newIdx = tailStart + k;
                string oldPfx = $"{prefix}[{oldIdx}].";
                string newPfx = $"{prefix}[{newIdx}].";
                List<CaptureEvent> blk = blocks[oldIdx];
                for (int j = 0; j < blk.Count; j++)
                {
                    CaptureEvent ev = blk[j];
                    string np = newPfx + ev.ProgramPath[oldPfx.Length..];
                    int seq = origSeqs[seqPos++];
                    if (j == 0 && ev is InvokeEvent itemInv && itemInv.Args.Count == 1)
                    {
                        string idxStr = newIdx.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        rebuilt.Add(itemInv with { Seq = seq, ProgramPath = np, Args = [itemInv.Args[0] with { Integer = idxStr, Display = itemInv.Args[0].Display is null ? null : idxStr }] });
                    }
                    else
                    {
                        rebuilt.Add(ev with { Seq = seq, ProgramPath = np });
                    }
                }
            }
            for (int p = 0; p < rebuilt.Count; p++)
            {
                evs[spanStart + p] = rebuilt[p];
            }
        }
    }

    [Fact]
    public void Q107_record_matches_when_OpenSchema27_and_Relations_enumerate_Rel_GUIDs_in_different_order()
    {
        string recordPath = Path.Combine(RepoRoot(), Q107RecordRelPath.Replace('/', Path.DirectorySeparatorChar));
        EvidenceRecord retained = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(retained.Capture);

        // Oracle ACCDB rows 13..16: [0]=C_UnnIn_Dao (Rel_00E7...), [1]=C_UnnTb_Dao (Rel_1DCC...), [2]=C_UnnIn_Ado (Rel_5CB0...), [3]=C_UnnTb_Ado (Rel_EC6D...)
        // Candidate ACCDB generates ascending GUIDs sorting [3]=C_UnnTb_Ado, [2]=C_UnnIn_Ado, [1]=C_UnnTb_Dao, [0]=C_UnnIn_Dao (exact CP63 mismatch order!).
        // Oracle MDB rows 13..16: [0]=C_UnnIn_Dao (Rel_5967...), [1]=C_UnnTb_Ado (Rel_701E...), [2]=C_UnnIn_Ado (Rel_9848...), [3]=C_UnnTb_Dao (Rel_FD78...)
        // Candidate MDB generates ascending GUIDs sorting [2]=C_UnnIn_Ado, [3]=C_UnnTb_Dao, [0]=C_UnnIn_Dao, [1]=C_UnnTb_Ado.
        var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Rel_EC6D1890_4D54_4976"] = "Rel_10000001_AAAA_4001", // ACCDB C_UnnTb_Ado
            ["Rel_5CB0E902_11AD_4BC3"] = "Rel_20000002_BBBB_4002", // ACCDB C_UnnIn_Ado
            ["Rel_1DCC5724_4440_4912"] = "Rel_30000003_CCCC_4003", // ACCDB C_UnnTb_Dao
            ["Rel_00E766D2_CA64_4A2D"] = "Rel_40000004_DDDD_4004", // ACCDB C_UnnIn_Dao

            ["Rel_98486DE9_393C_45D2"] = "Rel_11111111_EEEE_4005", // MDB C_UnnIn_Ado
            ["Rel_FD78243D_1FAB_43AE"] = "Rel_22222222_FFFF_4006", // MDB C_UnnTb_Dao
            ["Rel_5967CFCA_BC8C_4D19"] = "Rel_33333333_1111_4007", // MDB C_UnnIn_Dao
            ["Rel_701EF48F_AC30_45FC"] = "Rel_44444444_2222_4008", // MDB C_UnnTb_Ado
        };

        Capture candidate = BuildPermutedQ107Candidate(
            retained.Capture!,
            replacements,
            accdbTailOrder: [3, 2, 1, 0],
            mdbTailOrder: [2, 3, 0, 1]);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb",
            "oracle", retained.Capture!,
            "candidate", candidate,
            CalcDbModule,
            CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Empty(traceVerdict.Differences);
        Assert.Contains(traceVerdict.Notes, n => n.Contains("canonically ordered 8/8 contiguous generated Rel_ OpenSchema GetRows row(s)", StringComparison.Ordinal));
        Assert.Contains(traceVerdict.Notes, n => n.Contains("canonically ordered 8/8 contiguous generated Rel_ Relations-loop item(s)", StringComparison.Ordinal));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "r-q107-ready-gate/ddl-fk-multi-unnamed-and-notnull-accdb-mdb",
            "oracle", retained.Capture!,
            "candidate", candidate,
            CalcDbModule,
            CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);
        Assert.Empty(structuralVerdict.Differences);
    }

    [Fact]
    public void Q107_OpenSchema27_still_fails_on_named_row_swap_boundary_cross_column_diff_and_Rel_identity_mismatch()
    {
        string recordPath = Path.Combine(RepoRoot(), Q107RecordRelPath.Replace('/', Path.DirectorySeparatorChar));
        EvidenceRecord retained = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(retained.Capture);

        var replacements = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Rel_EC6D1890_4D54_4976"] = "Rel_10000001_AAAA_4001",
            ["Rel_5CB0E902_11AD_4BC3"] = "Rel_20000002_BBBB_4002",
            ["Rel_1DCC5724_4440_4912"] = "Rel_30000003_CCCC_4003",
            ["Rel_00E766D2_CA64_4A2D"] = "Rel_40000004_DDDD_4004",
            ["Rel_98486DE9_393C_45D2"] = "Rel_11111111_EEEE_4005",
            ["Rel_FD78243D_1FAB_43AE"] = "Rel_22222222_FFFF_4006",
            ["Rel_5967CFCA_BC8C_4D19"] = "Rel_33333333_1111_4007",
            ["Rel_701EF48F_AC30_45FC"] = "Rel_44444444_2222_4008",
        };

        // 1. Swap two explicitly named FK rows (row 0 FK_CCA <-> row 1 FK_CCBA) in call 52 -> MUST fail strictly.
        Capture swappedNamed = BuildPermutedQ107Candidate(
            retained.Capture!,
            replacements,
            accdbTailOrder: [3, 2, 1, 0],
            mdbTailOrder: [2, 3, 0, 1],
            mutateAfter: evs => SwapGetRows(evs, "52", 18, 0, 1));
        ComparisonRecord namedVerdict = CallTraceComparison.Compare("q107/swap-named", "oracle", retained.Capture!, "candidate", swappedNamed, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, namedVerdict.Status);
        Assert.Contains(namedVerdict.Differences, d => d.Path.StartsWith("52 ", StringComparison.Ordinal));

        // 2. Cross named/unnamed boundary (swap named row 12 FK_MTD2 <-> generated row 13) -> MUST fail strictly.
        Capture crossedBoundary = BuildPermutedQ107Candidate(
            retained.Capture!,
            replacements,
            accdbTailOrder: [3, 2, 1, 0],
            mdbTailOrder: [2, 3, 0, 1],
            mutateAfter: evs => SwapGetRows(evs, "52", 18, 12, 13));
        ComparisonRecord boundaryVerdict = CallTraceComparison.Compare("q107/cross-boundary", "oracle", retained.Capture!, "candidate", crossedBoundary, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, boundaryVerdict.Status);
        Assert.Contains(boundaryVerdict.Differences, d => d.Path.StartsWith("52 ", StringComparison.Ordinal));

        // 3. Mismatched within-capture Rel_<GUID> identity between OpenSchema(27) and Database.Relations
        //    (cross-wire C_UnnTb_Ado's Name in Relations call 63[13].0 to C_UnnIn_Ado's Rel_<GUID>) -> MUST fail strictly.
        Capture splitIdentity = BuildPermutedQ107Candidate(
            retained.Capture!,
            replacements,
            accdbTailOrder: [3, 2, 1, 0],
            mdbTailOrder: [2, 3, 0, 1],
            mutateAfter: evs =>
            {
                int idx = evs.FindIndex(e => e.ProgramPath == "63[13].0");
                Assert.True(idx >= 0);
                evs[idx] = ((InvokeEvent)evs[idx]) with { Result = Bstr("Rel_20000002_BBBB_4002") };
            });
        ComparisonRecord identityVerdict = CallTraceComparison.Compare("q107/split-identity", "oracle", retained.Capture!, "candidate", splitIdentity, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, identityVerdict.Status);
        Assert.Contains(identityVerdict.Differences, d => d.Path.StartsWith("63[", StringComparison.Ordinal));

        // 4. Mismatched non-GUID column (UPDATE_RULE on generated row 13) -> MUST fail strictly.
        Capture badColumn = BuildPermutedQ107Candidate(
            retained.Capture!,
            replacements,
            accdbTailOrder: [3, 2, 1, 0],
            mdbTailOrder: [2, 3, 0, 1],
            mutateAfter: evs =>
            {
                int idx = evs.FindIndex(e => e.ProgramPath == "52");
                var inv = (InvokeEvent)evs[idx];
                var elems = new List<CapturedValue>(inv.Result!.Array!.Elements!);
                elems[(13 * 18) + 13] = TextOnlyBstr("CASCADE");
                evs[idx] = inv with { Result = inv.Result with { Array = inv.Result.Array with { Elements = elems } } };
            });
        ComparisonRecord colVerdict = CallTraceComparison.Compare("q107/bad-col", "oracle", retained.Capture!, "candidate", badColumn, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, colVerdict.Status);
        Assert.Contains(colVerdict.Differences, d => d.Path.StartsWith("52 ", StringComparison.Ordinal));

        static void SwapGetRows(List<CaptureEvent> evs, string path, int colCount, int rowA, int rowB)
        {
            int idx = evs.FindIndex(e => e.ProgramPath == path);
            Assert.True(idx >= 0);
            var inv = (InvokeEvent)evs[idx];
            var elems = new List<CapturedValue>(inv.Result!.Array!.Elements!);
            for (int c = 0; c < colCount; c++)
            {
                (elems[(rowA * colCount) + c], elems[(rowB * colCount) + c]) =
                    (elems[(rowB * colCount) + c], elems[(rowA * colCount) + c]);
            }
            evs[idx] = inv with { Result = inv.Result with { Array = inv.Result.Array with { Elements = elems } } };
        }
    }

    [Fact]
    public void OpenSchema27_unsorted_Rel_rows_row_count_mismatch_and_multicol_ordinal_swap_fail_strictly()
    {
        // 1. Candidate emits Rel_<GUID> rows in DESCENDING Rel_ order -> NOT canonicalized -> fails strictly.
        Capture oracle = MakeCapture(@"C:\a", null,
            OpenSchemaCall(1, "1", 27, "rs"),
            GetRowsCall(2, "2", "rs", 18,
                ForeignKeyRow("P", "ID", "C_B", "P1", 1, "PK_P", "Rel_11111111_AAAA_4001"),
                ForeignKeyRow("P", "ID", "C_A", "P1", 1, "PK_P", "Rel_22222222_BBBB_4002")));
        Capture unsortedCand = MakeCapture(@"C:\b", "calcdb",
            OpenSchemaCall(1, "1", 27, "rs"),
            GetRowsCall(2, "2", "rs", 18,
                ForeignKeyRow("P", "ID", "C_B", "P1", 1, "PK_P", "Rel_FFFFFFFF_CCCC_4003"),
                ForeignKeyRow("P", "ID", "C_A", "P1", 1, "PK_P", "Rel_00000001_DDDD_4004")));
        Assert.Equal(ComparisonStatus.Mismatched, CallTraceComparison.Compare("synthetic/unsorted", "oracle", oracle, "candidate", unsortedCand, CalcDbModule).Status);

        // 2. Row count mismatch -> fails strictly.
        Capture shortCand = MakeCapture(@"C:\b", "calcdb",
            OpenSchemaCall(1, "1", 27, "rs"),
            GetRowsCall(2, "2", "rs", 18,
                ForeignKeyRow("P", "ID", "C_A", "P1", 1, "PK_P", "Rel_00000001_DDDD_4004")));
        Assert.Equal(ComparisonStatus.Mismatched, CallTraceComparison.Compare("synthetic/count", "oracle", oracle, "candidate", shortCand, CalcDbModule).Status);

        // 3. Multi-column unnamed FKs: reordering two 2-column unnamed FKs matches, while swapping ORDINAL 1/2 within one FK fails.
        Capture mcOracle = MakeCapture(@"C:\a", null,
            OpenSchemaCall(1, "1", 27, "rs"),
            GetRowsCall(2, "2", "rs", 18,
                ForeignKeyRow("P", "A", "C_Two", "FA", 1, "PK_P", "Rel_11111111_AAAA_4001"),
                ForeignKeyRow("P", "B", "C_Two", "FB", 2, "PK_P", "Rel_11111111_AAAA_4001"),
                ForeignKeyRow("P", "A", "C_One", "FA", 1, "PK_P", "Rel_22222222_BBBB_4002"),
                ForeignKeyRow("P", "B", "C_One", "FB", 2, "PK_P", "Rel_22222222_BBBB_4002")));
        Capture mcCandMatch = MakeCapture(@"C:\b", "calcdb",
            OpenSchemaCall(1, "1", 27, "rs"),
            GetRowsCall(2, "2", "rs", 18,
                ForeignKeyRow("P", "A", "C_One", "FA", 1, "PK_P", "Rel_33333333_CCCC_4003"),
                ForeignKeyRow("P", "B", "C_One", "FB", 2, "PK_P", "Rel_33333333_CCCC_4003"),
                ForeignKeyRow("P", "A", "C_Two", "FA", 1, "PK_P", "Rel_44444444_DDDD_4004"),
                ForeignKeyRow("P", "B", "C_Two", "FB", 2, "PK_P", "Rel_44444444_DDDD_4004")));
        Assert.Equal(ComparisonStatus.Matched, CallTraceComparison.Compare("synthetic/mc-match", "oracle", mcOracle, "candidate", mcCandMatch, CalcDbModule).Status);

        Capture mcCandSwappedOrd = MakeCapture(@"C:\b", "calcdb",
            OpenSchemaCall(1, "1", 27, "rs"),
            GetRowsCall(2, "2", "rs", 18,
                ForeignKeyRow("P", "B", "C_One", "FB", 2, "PK_P", "Rel_33333333_CCCC_4003"),
                ForeignKeyRow("P", "A", "C_One", "FA", 1, "PK_P", "Rel_33333333_CCCC_4003"),
                ForeignKeyRow("P", "A", "C_Two", "FA", 1, "PK_P", "Rel_44444444_DDDD_4004"),
                ForeignKeyRow("P", "B", "C_Two", "FB", 2, "PK_P", "Rel_44444444_DDDD_4004")));
        Assert.Equal(ComparisonStatus.Mismatched, CallTraceComparison.Compare("synthetic/mc-ord-swap", "oracle", mcOracle, "candidate", mcCandSwappedOrd, CalcDbModule).Status);
    }

    [Fact]
    public void OpenSchema8_and_10_reordered_Rel_rows_match_while_non_OpenSchema_GetRows_stays_strict()
    {
        // OpenSchema(8) adSchemaKeyColumnUsage: 10 cols, col 2 = CONSTRAINT_NAME.
        Capture s8Oracle = MakeCapture(@"C:\a", null,
            OpenSchemaCall(1, "1", 8, "rs8"),
            GetRowsCall(2, "2", "rs8", 10,
                KeyColumnUsageRow("PK_P", "P", "ID", 1),
                KeyColumnUsageRow("Rel_11111111_AAAA_4001", "C_B", "P1", 1),
                KeyColumnUsageRow("Rel_22222222_BBBB_4002", "C_A", "P1", 1)));
        Capture s8Cand = MakeCapture(@"C:\b", "calcdb",
            OpenSchemaCall(1, "1", 8, "rs8"),
            GetRowsCall(2, "2", "rs8", 10,
                KeyColumnUsageRow("PK_P", "P", "ID", 1),
                KeyColumnUsageRow("Rel_33333333_CCCC_4003", "C_A", "P1", 1),
                KeyColumnUsageRow("Rel_44444444_DDDD_4004", "C_B", "P1", 1)));
        Assert.Equal(ComparisonStatus.Matched, CallTraceComparison.Compare("synthetic/os8", "oracle", s8Oracle, "candidate", s8Cand, CalcDbModule).Status);

        // OpenSchema(10) adSchemaTableConstraints: 10 cols, col 2 = CONSTRAINT_NAME.
        Capture s10Oracle = MakeCapture(@"C:\a", null,
            OpenSchemaCall(1, "1", 10, "rs10"),
            GetRowsCall(2, "2", "rs10", 10,
                TableConstraintRow("PK_P", "P", "PRIMARY KEY"),
                TableConstraintRow("Rel_11111111_AAAA_4001", "C_B", "FOREIGN KEY"),
                TableConstraintRow("Rel_22222222_BBBB_4002", "C_A", "FOREIGN KEY")));
        Capture s10Cand = MakeCapture(@"C:\b", "calcdb",
            OpenSchemaCall(1, "1", 10, "rs10"),
            GetRowsCall(2, "2", "rs10", 10,
                TableConstraintRow("PK_P", "P", "PRIMARY KEY"),
                TableConstraintRow("Rel_33333333_CCCC_4003", "C_A", "FOREIGN KEY"),
                TableConstraintRow("Rel_44444444_DDDD_4004", "C_B", "FOREIGN KEY")));
        Assert.Equal(ComparisonStatus.Matched, CallTraceComparison.Compare("synthetic/os10", "oracle", s10Oracle, "candidate", s10Cand, CalcDbModule).Status);

        // Non-OpenSchema Recordset GetRows (not bound by OpenSchema(27/8/10)) MUST NEVER reorder Rel_<GUID> rows.
        Capture plainOracle = MakeCapture(@"C:\a", null,
            GetRowsCall(1, "1", "rsPlain", 18,
                ForeignKeyRow("P", "ID", "C_B", "P1", 1, "PK_P", "Rel_11111111_AAAA_4001"),
                ForeignKeyRow("P", "ID", "C_A", "P1", 1, "PK_P", "Rel_22222222_BBBB_4002")));
        Capture plainCand = MakeCapture(@"C:\b", "calcdb",
            GetRowsCall(1, "1", "rsPlain", 18,
                ForeignKeyRow("P", "ID", "C_A", "P1", 1, "PK_P", "Rel_33333333_CCCC_4003"),
                ForeignKeyRow("P", "ID", "C_B", "P1", 1, "PK_P", "Rel_44444444_DDDD_4004")));
        Assert.Equal(ComparisonStatus.Mismatched, CallTraceComparison.Compare("synthetic/plain-rs", "oracle", plainOracle, "candidate", plainCand, CalcDbModule).Status);

        // OpenSchema(27) re-sorted via Recordset.Sort MUST NOT be canonically reordered (Gate 4 Finding #5).
        InvokeEvent sortPut = new()
        {
            Seq = 2,
            ProgramPath = "2",
            Target = "rsSorted",
            Member = "Sort",
            Flags = 4,
            Args = [Bstr("FK_TABLE_NAME DESC")],
            InvokeHresult = "0x00000000",
        };
        Capture sortedOracle = MakeCapture(@"C:\a", null,
            OpenSchemaCall(1, "1", 27, "rsSorted"),
            sortPut,
            GetRowsCall(3, "3", "rsSorted", 18,
                ForeignKeyRow("P", "ID", "C_B", "P1", 1, "PK_P", "Rel_11111111_AAAA_4001"),
                ForeignKeyRow("P", "ID", "C_A", "P1", 1, "PK_P", "Rel_22222222_BBBB_4002")));
        Capture sortedCand = MakeCapture(@"C:\b", "calcdb",
            OpenSchemaCall(1, "1", 27, "rsSorted"),
            sortPut,
            GetRowsCall(3, "3", "rsSorted", 18,
                ForeignKeyRow("P", "ID", "C_A", "P1", 1, "PK_P", "Rel_33333333_CCCC_4003"),
                ForeignKeyRow("P", "ID", "C_B", "P1", 1, "PK_P", "Rel_44444444_DDDD_4004")));
        Assert.Equal(ComparisonStatus.Mismatched, CallTraceComparison.Compare("synthetic/sorted-os27", "oracle", sortedOracle, "candidate", sortedCand, CalcDbModule).Status);
    }
}
