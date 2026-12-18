using CalcDb.Evidence;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 134 corpus comparison tests for <see cref="CallTraceComparison.LegacyComArrayElementsNormalization"/>
/// (<c>W-01/corpus-comparison</c>, <c>evidence/r-q2-cursor-dao/errnest-ado-recordset-event-error</c>):
/// accepts strictly more informative post-<c>BUG-CRB-106</c> candidate <c>VT_DISPATCH</c>/<c>VT_UNKNOWN</c>
/// <c>SAFEARRAY</c> element captures on <see cref="SinkCallEvent"/> arguments against legacy element-omitted oracle
/// records without weakening scalar/BSTR/DECIMAL/VARIANT comparisons, bounds/<c>elementVt</c> checks, or held-identity
/// numbering.
/// </summary>
public sealed class Wave134LegacyComArrayComparisonTests
{
    private const string CalcDbModule = "CalcDb.dll";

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
            QuestionKey = "qk1-synthetic",
            Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
                with
            { AttemptDirectory = attemptDir, Implementation = implementation },
            Events = events,
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
    }

    private static SinkCallEvent SinkWithArrayArg(string path, int dispId, CapturedValue arrayArg, string recordsetId = "u5") =>
        new()
        {
            Seq = 1,
            ProgramPath = path,
            Connection = "rev",
            DispId = dispId,
            Flags = 1,
            Args =
            [
                new CapturedValue { Vt = 3, Integer = "1" },
                arrayArg,
                new CapturedValue { Vt = 3, Integer = "1" },
                new CapturedValue { Vt = 13, Identity = recordsetId },
            ],
            ByRef = [false, false, true, false],
            ThreadId = 1,
            AtUtc = DateTimeOffset.UnixEpoch,
        };

    [Fact]
    public void Errnest_ado_recordset_event_error_matches_when_candidate_captures_VT_DISPATCH_SAFEARRAY_elements()
    {
        string recordPath = Path.Combine(
            RepoRoot(),
            "evidence",
            "r-q2-cursor-dao",
            "errnest-ado-recordset-event-error",
            "r-q2-cursor-dao.errnest-ado-recordset-event-error.8f5495ac7f.a1.json");
        EvidenceRecord retained = EvidenceJson.Read<EvidenceRecord>(recordPath);
        Assert.NotNull(retained.Capture);

        // Build a candidate capture identical to the retained oracle record except:
        // 1. ModulesEvent carries only the candidate module (no ACE/system ADO modules).
        // 2. Both programPath "19" SinkCallEvents (WillChangeField dispId=9 and FieldChangeComplete dispId=10)
        //    capture the Field VT_DISPATCH element inside args[1].array.elements and omit "unsupported",
        //    matching post-BUG-CRB-106 CalcDb.Oracle.Worker output.
        var candidateEvents = new List<CaptureEvent>(retained.Capture!.Events.Count);
        foreach (CaptureEvent ev in retained.Capture.Events)
        {
            if (ev is ModulesEvent m)
            {
                candidateEvents.Add(m with
                {
                    ModulePaths = m.Label == "after-create" ? [$@"C:\candidate\{CalcDbModule}"] : [],
                    Identities = [],
                });
                continue;
            }
            if (ev is SinkCallEvent sc && sc.ProgramPath == "19" && sc.DispId is 9 or 10)
            {
                var updatedArgs = new List<CapturedValue>(sc.Args);
                updatedArgs[1] = new CapturedValue
                {
                    Vt = 8201,
                    Array = new ArrayValue(9, [new ArrayBound(0, 1)])
                    {
                        ElementOrder = "dim1-fastest",
                        Elements =
                        [
                            new CapturedValue
                            {
                                Vt = 9,
                                VtName = "VT_DISPATCH",
                                Identity = "u7",
                                TypeName = "Field",
                                TypeIid = "{00001569-0000-0010-8000-00AA006D2EA4}",
                            },
                        ],
                    },
                };
                candidateEvents.Add(sc with { Args = updatedArgs });
                continue;
            }
            candidateEvents.Add(ev);
        }

        Capture candidate = retained.Capture with
        {
            Environment = retained.Capture.Environment with { Implementation = "calcdb" },
            Events = candidateEvents,
        };

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-q2-cursor-dao/errnest-ado-recordset-event-error",
            "ace",
            retained.Capture,
            "calcdb",
            candidate,
            CalcDbModule,
            CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Empty(traceVerdict.Differences);
        Assert.Equal(2, traceVerdict.Notes.Count(n => n.StartsWith(CallTraceComparison.LegacyComArrayElementsNormalization, StringComparison.Ordinal)));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "r-q2-cursor-dao/errnest-ado-recordset-event-error",
            "ace",
            retained.Capture,
            "calcdb",
            candidate,
            CalcDbModule,
            CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);
        Assert.Empty(structuralVerdict.Differences);
    }

    [Fact]
    public void Legacy_com_array_normalization_accepts_VT_UNKNOWN_and_preserves_subsequent_HeldIdentities_numbering()
    {
        // Even if the candidate's captured SAFEARRAY element carries an unheld COM identity ("u99") that does not
        // appear in the legacy oracle capture, normalizing before HeldIdentities keeps later lifetime labels aligned.
        CapturedValue legacyOracleArg = new()
        {
            Vt = 0x2000 | 13,
            Array = new ArrayValue(13, [new ArrayBound(0, 1)]),
            Unsupported = "SAFEARRAY of VARTYPE 13 with 1 dimension(s) and 1 element(s) is not captured element-wise.",
        };
        CapturedValue candidateArg = new()
        {
            Vt = 0x2000 | 13,
            Array = new ArrayValue(13, [new ArrayBound(0, 1)])
            {
                ElementOrder = "dim1-fastest",
                Elements = [new CapturedValue { Vt = 13, VtName = "VT_UNKNOWN", Identity = "u99" }],
            },
        };
        InvokeEvent laterInvokeOracle = new()
        {
            Seq = 2,
            ProgramPath = "20",
            Target = "cn",
            Member = "Errors",
            Flags = 2,
            Args = [],
            DispId = 11,
            InvokeHresult = "0x00000000",
            Result = new CapturedValue { Vt = 9, Identity = "u10" },
        };
        InvokeEvent laterInvokeCandidate = laterInvokeOracle with
        {
            Result = new CapturedValue { Vt = 9, Identity = "u42" },
        };

        Capture oracle = MakeCapture(@"C:\runs\a1", null, SinkWithArrayArg("19", 9, legacyOracleArg), laterInvokeOracle);
        Capture candidate = MakeCapture(@"C:\runs\a2", CalcDbModule, SinkWithArrayArg("19", 9, candidateArg), laterInvokeCandidate);

        ComparisonRecord verdict = CallTraceComparison.Compare("w134/vt-unknown-held-id", "ace", oracle, "calcdb", candidate, CalcDbModule);
        Assert.Equal(ComparisonStatus.Matched, verdict.Status);
        Assert.Single(verdict.Notes, n => n.StartsWith(CallTraceComparison.LegacyComArrayElementsNormalization, StringComparison.Ordinal));
    }

    [Fact]
    public void Legacy_com_array_normalization_keeps_scalar_arrays_elementVt_bounds_and_refused_elements_strict()
    {
        // 1. Scalar SAFEARRAY (VT_I4, elementVt = 3) with expected.Elements null vs actual.Elements non-null MUST FAIL.
        CapturedValue oracleScalar = new()
        {
            Vt = 0x2000 | 3,
            Array = new ArrayValue(3, [new ArrayBound(0, 1)]),
            Unsupported = "SAFEARRAY of VARTYPE 3 with 1 dimension(s) and 1 element(s) is not captured element-wise.",
        };
        CapturedValue candidateScalar = new()
        {
            Vt = 0x2000 | 3,
            Array = new ArrayValue(3, [new ArrayBound(0, 1)])
            {
                Elements = [new CapturedValue { Vt = 3, Integer = "7" }],
            },
        };
        ComparisonRecord scalarVerdict = CallTraceComparison.Compare(
            "w134/scalar-strict",
            "ace",
            MakeCapture(@"C:\runs\a1", null, SinkWithArrayArg("19", 9, oracleScalar)),
            "calcdb",
            MakeCapture(@"C:\runs\a2", CalcDbModule, SinkWithArrayArg("19", 9, candidateScalar)),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, scalarVerdict.Status);

        // 2. Mismatched elementVt (oracle 9 vs candidate 13) MUST FAIL.
        CapturedValue oracleDisp = new()
        {
            Vt = 0x2000 | 9,
            Array = new ArrayValue(9, [new ArrayBound(0, 1)]),
            Unsupported = "SAFEARRAY of VARTYPE 9 with 1 dimension(s) and 1 element(s) is not captured element-wise.",
        };
        CapturedValue candidateWrongVt = new()
        {
            Vt = 0x2000 | 13,
            Array = new ArrayValue(13, [new ArrayBound(0, 1)])
            {
                Elements = [new CapturedValue { Vt = 13, Identity = "u7" }],
            },
        };
        ComparisonRecord vtVerdict = CallTraceComparison.Compare(
            "w134/elementvt-strict",
            "ace",
            MakeCapture(@"C:\runs\a1", null, SinkWithArrayArg("19", 9, oracleDisp)),
            "calcdb",
            MakeCapture(@"C:\runs\a2", CalcDbModule, SinkWithArrayArg("19", 9, candidateWrongVt)),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, vtVerdict.Status);

        // 3. Mismatched bounds (oracle count 1 vs candidate count 2) MUST FAIL.
        CapturedValue candidateWrongBounds = new()
        {
            Vt = 0x2000 | 9,
            Array = new ArrayValue(9, [new ArrayBound(0, 2)])
            {
                Elements =
                [
                    new CapturedValue { Vt = 9, Identity = "u7" },
                    new CapturedValue { Vt = 9, Identity = "u8" },
                ],
            },
        };
        ComparisonRecord boundsVerdict = CallTraceComparison.Compare(
            "w134/bounds-strict",
            "ace",
            MakeCapture(@"C:\runs\a1", null, SinkWithArrayArg("19", 9, oracleDisp)),
            "calcdb",
            MakeCapture(@"C:\runs\a2", CalcDbModule, SinkWithArrayArg("19", 9, candidateWrongBounds)),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, boundsVerdict.Status);

        // 4. Candidate VT_DISPATCH array containing a refused element (SafeArrayGetElement failure) MUST FAIL.
        CapturedValue candidateRefusedElem = new()
        {
            Vt = 0x2000 | 9,
            Array = new ArrayValue(9, [new ArrayBound(0, 1)])
            {
                Elements = [new CapturedValue { Vt = 9, Unsupported = "SafeArrayGetElement 0x8002000B" }],
            },
        };
        ComparisonRecord refusedElemVerdict = CallTraceComparison.Compare(
            "w134/refused-element-strict",
            "ace",
            MakeCapture(@"C:\runs\a1", null, SinkWithArrayArg("19", 9, oracleDisp)),
            "calcdb",
            MakeCapture(@"C:\runs\a2", CalcDbModule, SinkWithArrayArg("19", 9, candidateRefusedElem)),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, refusedElemVerdict.Status);

        // 5. When the oracle capture already has elements, differing candidate elements MUST FAIL.
        CapturedValue oracleWithElements = new()
        {
            Vt = 0x2000 | 9,
            Array = new ArrayValue(9, [new ArrayBound(0, 1)])
            {
                Elements = [new CapturedValue { Vt = 9, Identity = "u7", TypeName = "Field" }],
            },
        };
        CapturedValue candidateDifferentType = new()
        {
            Vt = 0x2000 | 9,
            Array = new ArrayValue(9, [new ArrayBound(0, 1)])
            {
                Elements = [new CapturedValue { Vt = 9, Identity = "u7", TypeName = "Property" }],
            },
        };
        ComparisonRecord bothPresentVerdict = CallTraceComparison.Compare(
            "w134/both-elements-strict",
            "ace",
            MakeCapture(@"C:\runs\a1", null, SinkWithArrayArg("19", 9, oracleWithElements)),
            "calcdb",
            MakeCapture(@"C:\runs\a2", CalcDbModule, SinkWithArrayArg("19", 9, candidateDifferentType)),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, bothPresentVerdict.Status);

        // 6. Non-"dim1-fastest" ElementOrder MUST FAIL.
        CapturedValue candidateWrongOrder = new()
        {
            Vt = 0x2000 | 9,
            Array = new ArrayValue(9, [new ArrayBound(0, 1)])
            {
                ElementOrder = "row-major",
                Elements = [new CapturedValue { Vt = 9, Identity = "u7" }],
            },
        };
        ComparisonRecord orderVerdict = CallTraceComparison.Compare(
            "w134/element-order-strict",
            "ace",
            MakeCapture(@"C:\runs\a1", null, SinkWithArrayArg("19", 9, oracleDisp)),
            "calcdb",
            MakeCapture(@"C:\runs\a2", CalcDbModule, SinkWithArrayArg("19", 9, candidateWrongOrder)),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, orderVerdict.Status);

        // 7. Oracle lacking the legacy unsupported marker MUST NOT normalize (MUST FAIL).
        CapturedValue oracleNoUnsupported = new()
        {
            Vt = 0x2000 | 9,
            Array = new ArrayValue(9, [new ArrayBound(0, 1)]),
        };
        CapturedValue candidateValidDisp = new()
        {
            Vt = 0x2000 | 9,
            Array = new ArrayValue(9, [new ArrayBound(0, 1)])
            {
                ElementOrder = "dim1-fastest",
                Elements = [new CapturedValue { Vt = 9, Identity = "u7" }],
            },
        };
        ComparisonRecord noUnsupportedVerdict = CallTraceComparison.Compare(
            "w134/missing-oracle-unsupported-strict",
            "ace",
            MakeCapture(@"C:\runs\a1", null, SinkWithArrayArg("19", 9, oracleNoUnsupported)),
            "calcdb",
            MakeCapture(@"C:\runs\a2", CalcDbModule, SinkWithArrayArg("19", 9, candidateValidDisp)),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, noUnsupportedVerdict.Status);

        // 8. Cross-type COM element (VT_UNKNOWN element inside VT_DISPATCH SAFEARRAY) MUST FAIL.
        CapturedValue candidateCrossComVt = new()
        {
            Vt = 0x2000 | 9,
            Array = new ArrayValue(9, [new ArrayBound(0, 1)])
            {
                ElementOrder = "dim1-fastest",
                Elements = [new CapturedValue { Vt = 13, Identity = "u7" }],
            },
        };
        ComparisonRecord crossComVerdict = CallTraceComparison.Compare(
            "w134/cross-com-vt-strict",
            "ace",
            MakeCapture(@"C:\runs\a1", null, SinkWithArrayArg("19", 9, oracleDisp)),
            "calcdb",
            MakeCapture(@"C:\runs\a2", CalcDbModule, SinkWithArrayArg("19", 9, candidateCrossComVt)),
            CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, crossComVerdict.Status);
    }
}
