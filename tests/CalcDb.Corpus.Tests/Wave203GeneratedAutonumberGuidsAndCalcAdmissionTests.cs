using System.Globalization;
using System.Text;
using CalcDb.Evidence;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 203 Track 2 corpus comparison tests for:
/// <list type="bullet">
/// <item><see cref="CallTraceComparison.GeneratedAutonumberGuidsNormalization"/> (<c>II-15 §12</c>):
/// <c>evidence/r-q2-fmt-sort/ado-ddl-guid-accdb</c> (<c>064df3018d.a1</c> calls 17-21, 75-76, 107-108, 139-140),
/// <c>evidence/r-q2-fmt-sort/adox-autogenerate-accdb</c> (<c>683bf498b2.a1</c> calls 36-52, 109-110),
/// negative control <c>evidence/r-q-fmt-sort/auto-guid-random-accdb</c> (<c>00f1388de4.a1</c>),
/// within-capture GUID identity preservation, 16-byte <c>VT_ARRAY|VT_UI1</c> GUIDs, and explicit literal GUID refusal.</item>
/// <item><see cref="CallTraceComparison.LiveClockValuesNormalization"/> on
/// <c>evidence/r-cplx-rebuild/calc-admission</c> (<c>5dd6393f7b.a1</c> calls 27-28 <c>SELECT Now() AS X FROM T WHERE ID = 1</c>
/// and calls 56-57 <c>SELECT Date() AS X FROM T WHERE ID = 1</c>).</item>
/// </list>
/// </summary>
public sealed class Wave203GeneratedAutonumberGuidsAndCalcAdmissionTests
{
    private const string CalcDbModule = "CalcDb.dll";
    private const string AdoConnectionIid = "{00001550-0000-0010-8000-00AA006D2EA4}";
    private const string AdoRecordsetIid = "{00001556-0000-0010-8000-00AA006D2EA4}";
    private const string AdoFieldsIid = "{00001564-0000-0010-8000-00AA006D2EA4}";
    private const string AdoFieldIid = "{00001569-0000-0010-8000-00AA006D2EA4}";
    private const string DaoDatabaseIid = "{00000071-0000-0010-8000-00AA006D2EA4}";
    private const string DaoTableDefsIid = "{0000004B-0000-0010-8000-00AA006D2EA4}";
    private const string DaoTableDefIid = "{00000049-0000-0010-8000-00AA006D2EA4}";
    private const string DaoFieldsIid = "{00000053-0000-0010-8000-00AA006D2EA4}";
    private const string DaoField3Iid = "{00000057-0000-0010-8000-00AA006D2EA4}";
    private const string DaoRecordset2Iid = "{00000035-0000-0010-8000-00AA006D2EA4}";

    private const string AdoDdlGuidRelPath =
        "evidence/r-q2-fmt-sort/ado-ddl-guid-accdb/r-q2-fmt-sort.ado-ddl-guid-accdb.064df3018d.a1.json";

    private const string AdoxAutoGenRelPath =
        "evidence/r-q2-fmt-sort/adox-autogenerate-accdb/r-q2-fmt-sort.adox-autogenerate-accdb.683bf498b2.a1.json";

    private const string AutoGuidRandomRelPath =
        "evidence/r-q-fmt-sort/auto-guid-random-accdb/r-q-fmt-sort.auto-guid-random-accdb.00f1388de4.a1.json";

    private const string CalcAdmissionRelPath =
        "evidence/r-cplx-rebuild/calc-admission/r-cplx-rebuild.calc-admission.5dd6393f7b.a1.json";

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

    private static CapturedValue DaoGuidBstr(Guid guid) =>
        Bstr($"{{guid {{{guid.ToString("D").ToUpperInvariant()}}}}}");

    private static CapturedValue GuidUi1Array(Guid guid) => new()
    {
        Vt = 8209,
        Array = new ArrayValue(17, [new ArrayBound(0, 16)])
        {
            Bytes = Convert.ToHexStringLower(guid.ToByteArray()),
        },
    };

    private static CapturedValue DateVal(double oaDate) => new()
    {
        Vt = 7,
        Bits = Convert.ToHexStringLower(BitConverter.GetBytes(oaDate)),
        Display = oaDate.ToString("R", CultureInfo.InvariantCulture),
    };

    private static Capture MakeCapture(string attemptDir, string? implementation, params CaptureEvent[] calls)
    {
        var events = new List<CaptureEvent>(calls)
        {
            new ModulesEvent
            {
                Seq = calls.Length + 1,
                ProgramPath = "999",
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
            QuestionKey = "qk1-synthetic-auto-guid",
            Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
                with
            { AttemptDirectory = attemptDir, Implementation = implementation },
            Events = events,
            Artifacts = [],
            Execution = Execution.ReturnedSuccess,
            CaptureErrors = [],
        };
    }

    private static Capture CloneAsCandidateWithEventMap(Capture oracle, Func<CaptureEvent, CaptureEvent> mapEvent)
    {
        var events = new List<CaptureEvent>(oracle.Events.Count);
        foreach (CaptureEvent ev in oracle.Events)
        {
            if (ev is ModulesEvent m)
            {
                events.Add(m with { ModulePaths = [@"C:\deploy\" + CalcDbModule], Identities = [] });
            }
            else
            {
                events.Add(mapEvent(ev));
            }
        }
        return oracle with
        {
            AttemptId = oracle.AttemptId + ".cand",
            Environment = oracle.Environment with { Implementation = "calcdb" },
            Events = events,
        };
    }

    [Fact]
    public void Rule_and_StructuralRule_declare_generated_autonumber_guids_normalization()
    {
        PermittedNormalization n = Assert.Single(
            CallTraceComparison.Rule.Normalizations,
            x => x.Name == CallTraceComparison.GeneratedAutonumberGuidsNormalization);
        Assert.Contains("GenGUID()", n.Reason, StringComparison.Ordinal);
        Assert.Contains("AutoGenerate", n.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(
            CallTraceComparison.Rule.AcceptedDifferences,
            a => a.Id == CallTraceComparison.GeneratedAutonumberGuidsNormalization);
        Assert.Contains(
            CallTraceComparison.StructuralRule.Normalizations,
            x => x.Name == CallTraceComparison.GeneratedAutonumberGuidsNormalization);
    }

    [Fact]
    public void R_q2_ado_ddl_guid_accdb_real_record_normalizes_all_12_random_guids_and_rejects_duplicates_empty_and_wrong_id()
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), AdoDdlGuidRelPath));
        Capture oracle = Assert.IsType<Capture>(record.Capture);

        int replaced = 0;
        Capture candidate = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv
                && inv.Result is { Vt: 8, Text: { Length: 45 } t }
                && t.StartsWith("{guid {", StringComparison.Ordinal))
            {
                replaced++;
                return inv with { Result = DaoGuidBstr(Guid.Parse($"10000000-0000-4000-8000-{replaced:D12}")) };
            }
            return ev;
        });
        Assert.Equal(12, replaced);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-q2-ado-ddl-guid", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Contains(traceVerdict.Notes, n => n.Contains($"{CallTraceComparison.GeneratedAutonumberGuidsNormalization}: canonicalized 12 generated AutoNumber GUID value(s) (12/12 distinct)", StringComparison.Ordinal));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "r-q2-ado-ddl-guid", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);
        Assert.Contains(structuralVerdict.Notes, n => n.Contains($"{CallTraceComparison.GeneratedAutonumberGuidsNormalization}: canonicalized 12 generated AutoNumber GUID value(s)", StringComparison.Ordinal));

        // Negative 1: duplicate GUID across two rows (76[0].1[1].0 == 76[1].1[1].0) MUST stay strictly Mismatched!
        Guid dup = Guid.Parse("22222222-2222-4222-8222-222222222222");
        Capture duplicateGuid = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv && inv.ProgramPath is "76[0].1[1].0" or "76[1].1[1].0")
            {
                return inv with { Result = DaoGuidBstr(dup) };
            }
            return ev;
        });
        ComparisonRecord dupVerdict = CallTraceComparison.Compare(
            "r-q2-ado-ddl-guid-dup", "oracle", oracle, "cand", duplicateGuid, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Mismatched, dupVerdict.Status);
        Assert.NotNull(dupVerdict.FirstDifference);
        Assert.StartsWith("76[1].1[1].0 ", dupVerdict.FirstDifference!.Path, StringComparison.Ordinal);

        // Negative 2: Guid.Empty (all zeroes) MUST NOT normalize.
        Capture emptyGuid = CloneAsCandidateWithEventMap(oracle, ev =>
            ev is InvokeEvent inv && inv.ProgramPath == "76[0].1[1].0"
                ? inv with { Result = DaoGuidBstr(Guid.Empty) }
                : ev);
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("r-q2-ado-ddl-guid-empty", "oracle", oracle, "cand", emptyGuid, CalcDbModule).Status);

        // Negative 3: lowercase hex GUID BSTR MUST NOT normalize.
        Capture lowerGuid = CloneAsCandidateWithEventMap(oracle, ev =>
            ev is InvokeEvent inv && inv.ProgramPath == "76[0].1[1].0"
                ? inv with { Result = Bstr("{guid {10000000-0000-4000-8000-abcdef012345}}") }
                : ev);
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("r-q2-ado-ddl-guid-lower", "oracle", oracle, "cand", lowerGuid, CalcDbModule).Status);

        // Negative 4: mutating non-GUID ID column (76[0].1[0].0) stays strictly Mismatched.
        Capture wrongId = CloneAsCandidateWithEventMap(oracle, ev =>
            ev is InvokeEvent inv && inv.ProgramPath == "76[0].1[0].0"
                ? inv with { Result = new CapturedValue { Vt = 3, Integer = "99" } }
                : ev);
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("r-q2-ado-ddl-guid-wrongid", "oracle", oracle, "cand", wrongId, CalcDbModule).Status);
    }

    [Fact]
    public void R_q2_adox_autogenerate_accdb_real_record_normalizes_all_3_random_guids_and_rejects_duplicates()
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), AdoxAutoGenRelPath));
        Capture oracle = Assert.IsType<Capture>(record.Capture);

        int replaced = 0;
        Capture candidate = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv
                && inv.Result is { Vt: 8, Text: { Length: 45 } t }
                && t.StartsWith("{guid {", StringComparison.Ordinal))
            {
                replaced++;
                return inv with { Result = DaoGuidBstr(Guid.Parse($"30000000-0000-4000-8000-{replaced:D12}")) };
            }
            return ev;
        });
        Assert.Equal(3, replaced);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-q2-adox-auto", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Contains(traceVerdict.Notes, n => n.Contains($"{CallTraceComparison.GeneratedAutonumberGuidsNormalization}: canonicalized 3 generated AutoNumber GUID value(s) (3/3 distinct)", StringComparison.Ordinal));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "r-q2-adox-auto", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);

        // Negative: duplicate GUID across AX2 rows 0 and 1 MUST stay Mismatched.
        Guid dup = Guid.Parse("44444444-4444-4444-8444-444444444444");
        Capture duplicateGuid = CloneAsCandidateWithEventMap(oracle, ev =>
            ev is InvokeEvent inv && inv.ProgramPath is "110[0].1[1].0" or "110[1].1[1].0"
                ? inv with { Result = DaoGuidBstr(dup) }
                : ev);
        ComparisonRecord dupVerdict = CallTraceComparison.Compare(
            "r-q2-adox-auto-dup", "oracle", oracle, "cand", duplicateGuid, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, dupVerdict.Status);
        Assert.StartsWith("110[1].1[1].0 ", dupVerdict.FirstDifference!.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void R_q_auto_guid_random_accdb_failed_ddl_control_never_registers_or_emits_guid_notes()
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), AutoGuidRandomRelPath));
        Capture oracle = Assert.IsType<Capture>(record.Capture);
        Capture candidate = CloneAsCandidateWithEventMap(oracle, static ev => ev);

        ComparisonRecord verdict = CallTraceComparison.Compare(
            "r-q-auto-guid-control", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, verdict.Status);
        Assert.DoesNotContain(verdict.Notes, n => n.StartsWith(CallTraceComparison.GeneratedAutonumberGuidsNormalization, StringComparison.Ordinal));
    }

    [Fact]
    public void R_cplx_rebuild_calc_admission_real_record_normalizes_both_Now_and_Date_and_rejects_fractional_Date()
    {
        // evidence/r-cplx-rebuild/calc-admission (5dd6393f7b.a1):
        // call 27/28[0].1[0].2 = SELECT Now() AS X FROM T WHERE ID = 1 (VT_DATE 46343.061944444446)
        // call 56/57[0].1[0].2 = SELECT Date() AS X FROM T WHERE ID = 1 (VT_DATE 46343)
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), CalcAdmissionRelPath));
        Capture oracle = Assert.IsType<Capture>(record.Capture);

        bool sawNow = false;
        bool sawDate = false;
        Capture candidate = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv && inv.ProgramPath == "28[0].1[0].2" && inv.Result is { Vt: 7 })
            {
                sawNow = true;
                return inv with { Result = DateVal(46383.25) };
            }
            if (ev is InvokeEvent inv2 && inv2.ProgramPath == "57[0].1[0].2" && inv2.Result is { Vt: 7 })
            {
                sawDate = true;
                return inv2 with { Result = DateVal(46383.0) };
            }
            return ev;
        });
        Assert.True(sawNow);
        Assert.True(sawDate);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "calc-admission-clock", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Contains(traceVerdict.Notes, n => n.Contains($"{CallTraceComparison.LiveClockValuesNormalization}: normalized 1 SQL SELECT Now()", StringComparison.Ordinal));
        Assert.Contains(traceVerdict.Notes, n => n.Contains($"{CallTraceComparison.LiveClockValuesNormalization}: normalized 1 SQL SELECT Date()", StringComparison.Ordinal));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "calc-admission-clock", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);

        // Negative: SELECT Date() returning a non-integer fractional time component (46383.25) MUST fail at 57[0].1[0].2!
        Capture fractionalDate = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv && inv.ProgramPath == "28[0].1[0].2")
            {
                return inv with { Result = DateVal(46383.25) };
            }
            if (ev is InvokeEvent inv2 && inv2.ProgramPath == "57[0].1[0].2")
            {
                return inv2 with { Result = DateVal(46383.25) };
            }
            return ev;
        });
        ComparisonRecord badDate = CallTraceComparison.Compare(
            "calc-admission-frac-date", "oracle", oracle, "cand", fractionalDate, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Mismatched, badDate.Status);
        Assert.NotNull(badDate.FirstDifference);
        Assert.StartsWith("57[0].1[0].2 ", badDate.FirstDifference!.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Within_capture_identity_16byte_ui1_and_explicit_literal_guid_boundaries()
    {
        // 1. Within-capture identity + 16-byte VT_ARRAY|VT_UI1 on DAO CreateTableDef + dbGUID(15) + dbAutoIncrField(16).
        CaptureEvent[] MakeDaoAutoGuidCapture(string attemptDir, CapturedValue r1, CapturedValue r2, CapturedValue r1Again) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\g.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "db", Member = "CreateTableDef", Flags = 1,
                Args = [Bstr("DG")],
                InvokeHresult = "0x00000000", Bind = "td",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "_TableDef", TypeIid = DaoTableDefIid },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "td", Member = "CreateField", Flags = 1,
                Args = [Bstr("ID"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "f1",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "td", Member = "CreateField", Flags = 1,
                Args = [Bstr("G"), new CapturedValue { Vt = 3, Integer = "15" }],
                InvokeHresult = "0x00000000", Bind = "f2",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "f2", Member = "Attributes", Flags = 4,
                Args = [new CapturedValue { Vt = 3, Integer = "16" }],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 6, ProgramPath = "6", Target = "td", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u5", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 7, ProgramPath = "7", Target = "fl", Member = "Append", Flags = 1,
                Args = [new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Field3", TypeIid = DaoField3Iid }],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 8, ProgramPath = "8", Target = "fl", Member = "Append", Flags = 1,
                Args = [new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Field3", TypeIid = DaoField3Iid }],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 9, ProgramPath = "9", Target = "db", Member = "TableDefs", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "tds",
                Result = new CapturedValue { Vt = 9, Identity = "u6", TypeName = "TableDefs", TypeIid = DaoTableDefsIid },
            },
            new InvokeEvent
            {
                Seq = 10, ProgramPath = "10", Target = "tds", Member = "Append", Flags = 1,
                Args = [new CapturedValue { Vt = 9, Identity = "u2", TypeName = "_TableDef", TypeIid = DaoTableDefIid }],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 11, ProgramPath = "11", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("INSERT INTO DG (ID) VALUES (1)")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 12, ProgramPath = "12", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT ID, G FROM DG ORDER BY ID"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u7", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 13, ProgramPath = "13", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "rfl",
                Result = new CapturedValue { Vt = 9, Identity = "u8", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 14, ProgramPath = "14", Target = "rfl", Member = "Item", Flags = 3,
                Args = [Bstr("G")],
                InvokeHresult = "0x00000000", Bind = "fg",
                Result = new CapturedValue { Vt = 9, Identity = "u9", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent { Seq = 15, ProgramPath = "15", Target = "fg", Member = "Value", Flags = 2, Args = [], InvokeHresult = "0x00000000", Result = r1 },
            new InvokeEvent { Seq = 16, ProgramPath = "16", Target = "fg", Member = "Value", Flags = 2, Args = [], InvokeHresult = "0x00000000", Result = r2 },
            new InvokeEvent { Seq = 17, ProgramPath = "17", Target = "fg", Member = "Value", Flags = 2, Args = [], InvokeHresult = "0x00000000", Result = r1Again },
        ];

        Guid og1 = Guid.Parse("A1111111-1111-4111-8111-111111111111");
        Guid og2 = Guid.Parse("A2222222-2222-4222-8222-222222222222");
        Guid cg1 = Guid.Parse("B1111111-1111-4111-8111-111111111111");
        Guid cg2 = Guid.Parse("B2222222-2222-4222-8222-222222222222");
        Guid cg3 = Guid.Parse("B3333333-3333-4333-8333-333333333333");

        // Same GUID read twice (r1, r2, r1) matches (c1, c2, c1) for 16-byte VT_ARRAY|VT_UI1.
        Capture oUi1 = MakeCapture(@"C:\o", null, MakeDaoAutoGuidCapture(@"C:\o", GuidUi1Array(og1), GuidUi1Array(og2), GuidUi1Array(og1)));
        Capture cUi1Match = MakeCapture(@"C:\c", "calcdb", MakeDaoAutoGuidCapture(@"C:\c", GuidUi1Array(cg1), GuidUi1Array(cg2), GuidUi1Array(cg1)));
        Assert.Equal(ComparisonStatus.Matched, CallTraceComparison.Compare("ui1-identity", "o", oUi1, "c", cUi1Match, CalcDbModule).Status);

        // Breaking within-capture identity ((c1, c2, c3) instead of (c1, c2, c1)) MUST fail at step 17!
        Capture cUi1BrokenIdentity = MakeCapture(@"C:\c", "calcdb", MakeDaoAutoGuidCapture(@"C:\c", GuidUi1Array(cg1), GuidUi1Array(cg2), GuidUi1Array(cg3)));
        ComparisonRecord brokenIdVerdict = CallTraceComparison.Compare("ui1-broken-id", "o", oUi1, "c", cUi1BrokenIdentity, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, brokenIdVerdict.Status);
        Assert.StartsWith("17 ", brokenIdVerdict.FirstDifference!.Path, StringComparison.Ordinal);

        // Cross-format mismatch (BSTR vs 16-byte VT_ARRAY|VT_UI1) MUST fail!
        Capture cCrossFmt = MakeCapture(@"C:\c", "calcdb", MakeDaoAutoGuidCapture(@"C:\c", DaoGuidBstr(cg1), DaoGuidBstr(cg2), DaoGuidBstr(cg1)));
        Assert.Equal(ComparisonStatus.Mismatched, CallTraceComparison.Compare("ui1-vs-bstr", "o", oUi1, "c", cCrossFmt, CalcDbModule).Status);

        // 2. Explicit literal GUID inserted via SQL INSERT must NEVER normalize (even on a DEFAULT GenGUID() table!).
        Guid explicitGuid = Guid.Parse("55555555-5555-4555-8555-555555555555");
        Guid wrongReadGuid = Guid.Parse("66666666-6666-4666-8666-666666666666");
        CaptureEvent[] MakeExplicitLiteralInsertCapture(string attemptDir, Guid readRow1, Guid readRow2) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\lit.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new CreateEvent
            {
                Seq = 2, ProgramPath = "2", ProgId = "ADODB.Connection", Clsid = "{00000514-0000-0010-8000-00AA006D2EA4}",
                ClsidFromProgIdHresult = "0x00000000", CoCreateInstanceHresult = "0x00000000", Bind = "cn",
                Object = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "_Connection", TypeIid = AdoConnectionIid },
                Registration = new RegistrationView("test"),
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "cn", Member = "Open", Flags = 1,
                Args = [Bstr("Provider=Microsoft.ACE.OLEDB.12.0;Data Source=" + attemptDir + @"\lit.accdb")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "cn", Member = "Execute", Flags = 1,
                Args = [Bstr("CREATE TABLE GL (ID LONG, G UNIQUEIDENTIFIER DEFAULT GenGUID())")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr($"INSERT INTO GL (ID, G) VALUES (1, '{{guid {{{explicitGuid.ToString("D").ToUpperInvariant()}}}}}')")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 6, ProgramPath = "6", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("INSERT INTO GL (ID) VALUES (2)")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 7, ProgramPath = "7", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT * FROM GL ORDER BY ID"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 8, ProgramPath = "8", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 9, ProgramPath = "9", Target = "fl", Member = "Item", Flags = 3,
                Args = [new CapturedValue { Vt = 3, Integer = "1" }],
                InvokeHresult = "0x00000000", Bind = "f",
                Result = new CapturedValue { Vt = 9, Identity = "u5", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent { Seq = 10, ProgramPath = "10", Target = "f", Member = "Value", Flags = 2, Args = [], InvokeHresult = "0x00000000", Result = DaoGuidBstr(readRow1) },
            new InvokeEvent { Seq = 11, ProgramPath = "11", Target = "f", Member = "Value", Flags = 2, Args = [], InvokeHresult = "0x00000000", Result = DaoGuidBstr(readRow2) },
        ];

        Capture litOracle = MakeCapture(@"C:\o", null, MakeExplicitLiteralInsertCapture(@"C:\o", explicitGuid, og2));
        // Positive: row 1 matches explicitGuid literally, row 2 is fresh random cg2 -> Matched!
        Capture litMatch = MakeCapture(@"C:\c", "calcdb", MakeExplicitLiteralInsertCapture(@"C:\c", explicitGuid, cg2));
        Assert.Equal(ComparisonStatus.Matched, CallTraceComparison.Compare("lit-mixed-ok", "o", litOracle, "c", litMatch, CalcDbModule).Status);

        // Negative: row 1 returns a different GUID instead of explicitGuid -> MUST stay Mismatched at step 10!
        Capture litWrong = MakeCapture(@"C:\c", "calcdb", MakeExplicitLiteralInsertCapture(@"C:\c", wrongReadGuid, cg2));
        ComparisonRecord litWrongVerdict = CallTraceComparison.Compare("lit-mixed-wrong", "o", litOracle, "c", litWrong, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, litWrongVerdict.Status);
        Assert.StartsWith("10 ", litWrongVerdict.FirstDifference!.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Gate4_ImplicitAliases_ShadowBothLiveClockAndGeneratedGuidLookups()
    {
        // Gate 4 Major 1a: `SELECT #2024-01-01# X, Date() AS X FROM T` — column 0 has implicit alias X.
        // Reading Fields("X").Value reads column 0 (deterministic #2024-01-01#), NOT Date(); MUST stay Mismatched!
        CaptureEvent[] MakeImplicitDateAliasCapture(string attemptDir, double col0Val) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "OpenDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\t.accdb")],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT #2024-01-01# X, Date() AS X FROM T"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "fl", Member = "Item", Flags = 3,
                Args = [Bstr("X")],
                InvokeHresult = "0x00000000", Bind = "fx",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "fx", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Result = DateVal(col0Val),
            },
        ];

        Capture dOracle = MakeCapture(@"C:\o", null, MakeImplicitDateAliasCapture(@"C:\o", 45292.0));
        Capture dCand = MakeCapture(@"C:\c", "calcdb", MakeImplicitDateAliasCapture(@"C:\c", 45293.0));
        ComparisonRecord dVerdict = CallTraceComparison.Compare("g4-implicit-date-shadow", "o", dOracle, "c", dCand, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, dVerdict.Status);
        Assert.StartsWith("5 ", dVerdict.FirstDifference!.Path, StringComparison.Ordinal);

        // Gate 4 Major 1b: `SELECT OtherGuid G, G FROM G2` — column 0 has implicit alias G.
        // Reading Fields("G").Value reads column 0 (non-auto OtherGuid), MUST stay Mismatched!
        Guid og = Guid.Parse("A1111111-1111-4111-8111-111111111111");
        Guid cg = Guid.Parse("B1111111-1111-4111-8111-111111111111");
        CaptureEvent[] MakeImplicitGuidAliasCapture(string attemptDir, Guid readVal) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\g.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("CREATE TABLE G2 (OtherGuid UNIQUEIDENTIFIER, G UNIQUEIDENTIFIER DEFAULT GenGUID())")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("INSERT INTO G2 (OtherGuid) VALUES (NULL)")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT OtherGuid G, G FROM G2"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 6, ProgramPath = "6", Target = "fl", Member = "Item", Flags = 3,
                Args = [Bstr("G")],
                InvokeHresult = "0x00000000", Bind = "fg",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent
            {
                Seq = 7, ProgramPath = "7", Target = "fg", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Result = DaoGuidBstr(readVal),
            },
        ];

        Capture gOracle = MakeCapture(@"C:\o", null, MakeImplicitGuidAliasCapture(@"C:\o", og));
        Capture gCand = MakeCapture(@"C:\c", "calcdb", MakeImplicitGuidAliasCapture(@"C:\c", cg));
        ComparisonRecord gVerdict = CallTraceComparison.Compare("g4-implicit-guid-shadow", "o", gOracle, "c", gCand, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, gVerdict.Status);
        Assert.StartsWith("7 ", gVerdict.FirstDifference!.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Gate4_SchemaMutations_RetypeMultiAddAndCommittedDelete_FailClosed()
    {
        Guid og = Guid.Parse("A1111111-1111-4111-8111-111111111111");
        Guid cg = Guid.Parse("B1111111-1111-4111-8111-111111111111");

        CaptureEvent[] MakeSqlMutationCapture(string attemptDir, string mutationSql, Guid readVal) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\m.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("CREATE TABLE G2 (ID LONG, G UNIQUEIDENTIFIER DEFAULT GenGUID())")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("INSERT INTO G2 (ID) VALUES (1)")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr(mutationSql)],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT * FROM G2"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 6, ProgramPath = "6", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 7, ProgramPath = "7", Target = "fl", Member = "Item", Flags = 3,
                Args = [new CapturedValue { Vt = 3, Integer = "1" }],
                InvokeHresult = "0x00000000", Bind = "f1",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent
            {
                Seq = 8, ProgramPath = "8", Target = "f1", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Result = DaoGuidBstr(readVal),
            },
        ];

        // 1. Retyping G (`ALTER TABLE G2 ALTER COLUMN G TEXT(50)`) disqualifies G.
        Assert.Equal(
            ComparisonStatus.Mismatched,
            CallTraceComparison.Compare(
                "g4-retype",
                "o", MakeCapture(@"C:\o", null, MakeSqlMutationCapture(@"C:\o", "ALTER TABLE G2 ALTER COLUMN G TEXT(50)", og)),
                "c", MakeCapture(@"C:\c", "calcdb", MakeSqlMutationCapture(@"C:\c", "ALTER TABLE G2 ALTER COLUMN G TEXT(50)", cg)),
                CalcDbModule).Status);

        // 2. Multi-column ADD (`ALTER TABLE G2 ADD COLUMN A LONG, B TEXT(10)`) invalidates cached schema.
        Assert.Equal(
            ComparisonStatus.Mismatched,
            CallTraceComparison.Compare(
                "g4-multi-add",
                "o", MakeCapture(@"C:\o", null, MakeSqlMutationCapture(@"C:\o", "ALTER TABLE G2 ADD COLUMN A LONG, B TEXT(10)", og)),
                "c", MakeCapture(@"C:\c", "calcdb", MakeSqlMutationCapture(@"C:\c", "ALTER TABLE G2 ADD COLUMN A LONG, B TEXT(10)", cg)),
                CalcDbModule).Status);

        // 3. `INSERT INTO G2 (ID, G) SELECT ID, FixtureG FROM Src` disqualifies G (Gate 4 Minor 7).
        Assert.Equal(
            ComparisonStatus.Mismatched,
            CallTraceComparison.Compare(
                "g4-insert-select",
                "o", MakeCapture(@"C:\o", null, MakeSqlMutationCapture(@"C:\o", "INSERT INTO G2 (ID, G) SELECT ID, FixtureG FROM Src", og)),
                "c", MakeCapture(@"C:\c", "calcdb", MakeSqlMutationCapture(@"C:\c", "INSERT INTO G2 (ID, G) SELECT ID, FixtureG FROM Src", cg)),
                CalcDbModule).Status);

        // 4. Committed-table DAO `db.TableDefs.Item("G2").Fields.Delete "ID"` invalidates cached ordinals.
        CaptureEvent[] MakeCommittedDeleteCapture(string attemptDir, Guid readVal) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\cd.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("CREATE TABLE G2 (ID LONG, G UNIQUEIDENTIFIER DEFAULT GenGUID(), PlainG UNIQUEIDENTIFIER)")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("INSERT INTO G2 (ID) VALUES (1)")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "db", Member = "TableDefs", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "tds",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "TableDefs", TypeIid = DaoTableDefsIid },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "tds", Member = "Item", Flags = 3,
                Args = [Bstr("G2")],
                InvokeHresult = "0x00000000", Bind = "td",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "TableDef", TypeIid = DaoTableDefIid },
            },
            new InvokeEvent
            {
                Seq = 6, ProgramPath = "6", Target = "td", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "tfl",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 7, ProgramPath = "7", Target = "tfl", Member = "Delete", Flags = 1,
                Args = [Bstr("ID")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 8, ProgramPath = "8", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT * FROM G2"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u5", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 9, ProgramPath = "9", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u6", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 10, ProgramPath = "10", Target = "fl", Member = "Item", Flags = 3,
                Args = [new CapturedValue { Vt = 3, Integer = "1" }],
                InvokeHresult = "0x00000000", Bind = "f1",
                Result = new CapturedValue { Vt = 9, Identity = "u7", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent
            {
                Seq = 11, ProgramPath = "11", Target = "f1", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Result = DaoGuidBstr(readVal),
            },
        ];

        Assert.Equal(
            ComparisonStatus.Mismatched,
            CallTraceComparison.Compare(
                "g4-committed-delete",
                "o", MakeCapture(@"C:\o", null, MakeCommittedDeleteCapture(@"C:\o", og)),
                "c", MakeCapture(@"C:\c", "calcdb", MakeCommittedDeleteCapture(@"C:\c", cg)),
                CalcDbModule).Status);
    }

    [Fact]
    public void Gate4_AddNewAliasAndAbandon_AndBstrBytesKeyPreservation()
    {
        Guid og = Guid.Parse("A1111111-1111-4111-8111-111111111111");
        Guid cg = Guid.Parse("B1111111-1111-4111-8111-111111111111");

        // 1. Gate 4 Minor 4a: assigning aliased Field("AliasG").Value = Null during AddNew must suppress
        // marking G in AutoPopulatedColumns.
        CaptureEvent[] MakeAliasedAddNewCapture(string attemptDir, Guid readVal) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\aa.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("CREATE TABLE G2 (ID LONG, G UNIQUEIDENTIFIER DEFAULT GenGUID())")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT ID, G AS AliasG FROM G2"), new CapturedValue { Vt = 3, Integer = "2" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "fl", Member = "Item", Flags = 3,
                Args = [Bstr("AliasG")],
                InvokeHresult = "0x00000000", Bind = "fg",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent { Seq = 6, ProgramPath = "6", Target = "rs", Member = "AddNew", Flags = 1, Args = [], InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 } },
            new InvokeEvent { Seq = 7, ProgramPath = "7", Target = "fg", Member = "Value", Flags = 4, Args = [new CapturedValue { Vt = 1 }], InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 } },
            new InvokeEvent { Seq = 8, ProgramPath = "8", Target = "rs", Member = "Update", Flags = 1, Args = [], InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 } },
            new InvokeEvent
            {
                Seq = 9, ProgramPath = "9", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT ID, G FROM G2"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "rs2",
                Result = new CapturedValue { Vt = 9, Identity = "u5", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 10, ProgramPath = "10", Target = "rs2", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl2",
                Result = new CapturedValue { Vt = 9, Identity = "u6", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 11, ProgramPath = "11", Target = "fl2", Member = "Item", Flags = 3,
                Args = [Bstr("G")],
                InvokeHresult = "0x00000000", Bind = "fg2",
                Result = new CapturedValue { Vt = 9, Identity = "u7", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent { Seq = 12, ProgramPath = "12", Target = "fg2", Member = "Value", Flags = 2, Args = [], InvokeHresult = "0x00000000", Result = DaoGuidBstr(readVal) },
        ];

        Assert.Equal(
            ComparisonStatus.Mismatched,
            CallTraceComparison.Compare(
                "g4-addnew-alias-assigned",
                "o", MakeCapture(@"C:\o", null, MakeAliasedAddNewCapture(@"C:\o", og)),
                "c", MakeCapture(@"C:\c", "calcdb", MakeAliasedAddNewCapture(@"C:\c", cg)),
                CalcDbModule).Status);

        // 2. Gate 4 Minor 4b: abandoned AddNew (MoveFirst before Edit+Update) must NOT mark G auto-populated.
        CaptureEvent[] MakeAbandonedAddNewCapture(string attemptDir, Guid readVal) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\ab.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("CREATE TABLE G2 (ID LONG, G UNIQUEIDENTIFIER DEFAULT GenGUID())")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("G2"), new CapturedValue { Vt = 3, Integer = "2" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent { Seq = 4, ProgramPath = "4", Target = "rs", Member = "AddNew", Flags = 1, Args = [], InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 } },
            new InvokeEvent { Seq = 5, ProgramPath = "5", Target = "rs", Member = "MoveFirst", Flags = 1, Args = [], InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 } },
            new InvokeEvent { Seq = 6, ProgramPath = "6", Target = "rs", Member = "Edit", Flags = 1, Args = [], InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 } },
            new InvokeEvent { Seq = 7, ProgramPath = "7", Target = "rs", Member = "Update", Flags = 1, Args = [], InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 } },
            new InvokeEvent
            {
                Seq = 8, ProgramPath = "8", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT ID, G FROM G2"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "rs2",
                Result = new CapturedValue { Vt = 9, Identity = "u5", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 9, ProgramPath = "9", Target = "rs2", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl2",
                Result = new CapturedValue { Vt = 9, Identity = "u6", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 10, ProgramPath = "10", Target = "fl2", Member = "Item", Flags = 3,
                Args = [Bstr("G")],
                InvokeHresult = "0x00000000", Bind = "fg2",
                Result = new CapturedValue { Vt = 9, Identity = "u7", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent { Seq = 11, ProgramPath = "11", Target = "fg2", Member = "Value", Flags = 2, Args = [], InvokeHresult = "0x00000000", Result = DaoGuidBstr(readVal) },
        ];

        Assert.Equal(
            ComparisonStatus.Mismatched,
            CallTraceComparison.Compare(
                "g4-addnew-abandoned",
                "o", MakeCapture(@"C:\o", null, MakeAbandonedAddNewCapture(@"C:\o", og)),
                "c", MakeCapture(@"C:\c", "calcdb", MakeAbandonedAddNewCapture(@"C:\c", cg)),
                CalcDbModule).Status);

        // 3. Gate 4 Minor 6: RewriteGuidJsonNode must NOT inject "bytes" when absent on one side.
        CapturedValue DaoGuidBstrNoBytes(Guid g)
        {
            string text = $"{{guid {{{g.ToString("D").ToUpperInvariant()}}}}}";
            return new CapturedValue
            {
                Vt = 8,
                ByteLength = Encoding.Unicode.GetByteCount(text),
                Bytes = null,
                Text = text,
            };
        }

        CaptureEvent[] MakeBytesCheckCapture(string attemptDir, CapturedValue readVal) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\bk.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("CREATE TABLE G2 (ID LONG, G UNIQUEIDENTIFIER DEFAULT GenGUID())")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "db", Member = "Execute", Flags = 1,
                Args = [Bstr("INSERT INTO G2 (ID) VALUES (1)")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "db", Member = "OpenRecordset", Flags = 1,
                Args = [Bstr("SELECT ID, G FROM G2"), new CapturedValue { Vt = 3, Integer = "4" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Recordset2", TypeIid = DaoRecordset2Iid },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Fields", TypeIid = DaoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 6, ProgramPath = "6", Target = "fl", Member = "Item", Flags = 3,
                Args = [Bstr("G")],
                InvokeHresult = "0x00000000", Bind = "fg",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent { Seq = 7, ProgramPath = "7", Target = "fg", Member = "Value", Flags = 2, Args = [], InvokeHresult = "0x00000000", Result = readVal },
        ];

        // Both omit "bytes" -> Matched!
        Assert.Equal(
            ComparisonStatus.Matched,
            CallTraceComparison.Compare(
                "g4-both-no-bytes",
                "o", MakeCapture(@"C:\o", null, MakeBytesCheckCapture(@"C:\o", DaoGuidBstrNoBytes(og))),
                "c", MakeCapture(@"C:\c", "calcdb", MakeBytesCheckCapture(@"C:\c", DaoGuidBstrNoBytes(cg))),
                CalcDbModule).Status);

        // One omits "bytes" and the other includes "bytes" -> MUST stay Mismatched!
        Assert.Equal(
            ComparisonStatus.Mismatched,
            CallTraceComparison.Compare(
                "g4-bytes-presence-mismatch",
                "o", MakeCapture(@"C:\o", null, MakeBytesCheckCapture(@"C:\o", DaoGuidBstrNoBytes(og))),
                "c", MakeCapture(@"C:\c", "calcdb", MakeBytesCheckCapture(@"C:\c", DaoGuidBstr(cg))),
                CalcDbModule).Status);
    }
}
