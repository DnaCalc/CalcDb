using System.Globalization;
using System.Text;
using CalcDb.Evidence;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// Wave 202 Track 2 corpus comparison tests for <see cref="CallTraceComparison.LiveClockValuesNormalization"/>
/// (<c>II-15 §12</c>):
/// <list type="bullet">
/// <item><c>evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb</c> (<c>46c36f97ba.a1</c>):
/// run-created <c>OpenSchema(16)</c> (<c>adSchemaProcedures</c>) and <c>OpenSchema(23)</c> (<c>adSchemaViews</c>)
/// <c>DATE_CREATED</c>/<c>DATE_MODIFIED</c> live clock values.</item>
/// <item><c>evidence/r-q-fmt-sort/query-props-accdb</c> (<c>06338a8d15.a1</c>): run-created DAO
/// <c>DateCreated</c>/<c>LastUpdated</c> property values.</item>
/// <item><c>evidence/r-ado-1b/fields-meta-expressions</c> (<c>79b112b382.a1</c>): bare SQL <c>SELECT ..., Now() AS e18</c>
/// live clock values while <c>CDate(0)</c> and <c>#2024-01-02#</c> stay strictly compared.</item>
/// </list>
/// </summary>
public sealed class Wave202LiveClockValuesComparisonTests
{
    private const string CalcDbModule = "CalcDb.dll";
    private const string AdoConnectionIid = "{00001550-0000-0010-8000-00AA006D2EA4}";
    private const string AdoRecordsetIid = "{00001556-0000-0010-8000-00AA006D2EA4}";
    private const string AdoFieldsIid = "{00001564-0000-0010-8000-00AA006D2EA4}";
    private const string AdoFieldIid = "{00001569-0000-0010-8000-00AA006D2EA4}";
    private const string DaoDatabaseIid = "{00000071-0000-0010-8000-00AA006D2EA4}";
    private const string DaoTableDefsIid = "{0000004B-0000-0010-8000-00AA006D2EA4}";
    private const string DaoTableDefIid = "{00000049-0000-0010-8000-00AA006D2EA4}";
    private const string DaoQueryDefIid = "{00000079-0000-0010-8000-00AA006D2EA4}";
    private const string DaoPropertiesIid = "{00000029-0000-0010-8000-00AA006D2EA4}";
    private const string DaoPropertyIid = "{00000027-0000-0010-8000-00AA006D2EA4}";
    private const string DaoField3Iid = "{00000057-0000-0010-8000-00AA006D2EA4}";

    private const string Q111RecordRelPath =
        "evidence/r-q111-ready-gate/ado-openschema-extended-and-command-refresh-accdb-mdb/r-q111-ready-gate.ado-openschema-extended-and-command-refresh-accdb-mdb.46c36f97ba.a1.json";

    private const string QFmtSortQueryPropsRelPath =
        "evidence/r-q-fmt-sort/query-props-accdb/r-q-fmt-sort.query-props-accdb.06338a8d15.a1.json";

    private const string AdoFieldsMetaExprRelPath =
        "evidence/r-ado-1b/fields-meta-expressions/r-ado-1b.fields-meta-expressions.79b112b382.a1.json";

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

    private static CapturedValue DateVal(double oaDate) => new()
    {
        Vt = 7,
        Bits = Convert.ToHexStringLower(BitConverter.GetBytes(oaDate)),
        Display = oaDate.ToString("R", CultureInfo.InvariantCulture),
    };

    private static CapturedValue NullVal() => new() { Vt = 1 };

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
            QuestionKey = "qk1-synthetic-live-clock",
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

    private static CapturedValue ShiftDate(CapturedValue val, double deltaDays)
    {
        Assert.Equal(7, val.Vt);
        byte[] bytes = Convert.FromHexString(val.Bits!);
        double shifted = BitConverter.ToDouble(bytes, 0) + deltaDays;
        return DateVal(shifted);
    }

    [Fact]
    public void Rule_and_StructuralRule_declare_live_clock_values_normalization()
    {
        PermittedNormalization n = Assert.Single(
            CallTraceComparison.Rule.Normalizations,
            x => x.Name == CallTraceComparison.LiveClockValuesNormalization);
        Assert.Contains("OpenSchema(16/20/23)", n.Reason, StringComparison.Ordinal);
        Assert.Contains("DateCreated", n.Reason, StringComparison.Ordinal);
        Assert.Contains("Now()", n.Reason, StringComparison.Ordinal);
        Assert.DoesNotContain(
            CallTraceComparison.Rule.AcceptedDifferences,
            a => a.Id == CallTraceComparison.LiveClockValuesNormalization);
        Assert.Contains(
            CallTraceComparison.StructuralRule.Normalizations,
            x => x.Name == CallTraceComparison.LiveClockValuesNormalization);
    }

    [Fact]
    public void R_q111_real_record_OpenSchema_16_and_23_live_clock_dates_normalize_under_trace_and_structural()
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), Q111RecordRelPath));
        Capture oracle = Assert.IsType<Capture>(record.Capture);
        int shiftedCount = 0;
        Capture candidate = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv && inv.Result is { Vt: 7 } res)
            {
                shiftedCount++;
                return inv with { Result = ShiftDate(res, 1.25) };
            }
            return ev;
        });
        Assert.Equal(12, shiftedCount);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-q111-live-clock", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Contains(traceVerdict.Notes, n => n.Contains($"{CallTraceComparison.LiveClockValuesNormalization}: normalized 12 run-created OpenSchema", StringComparison.Ordinal));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "r-q111-live-clock", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);
        Assert.Contains(structuralVerdict.Notes, n => n.Contains($"{CallTraceComparison.LiveClockValuesNormalization}: normalized 12 run-created OpenSchema", StringComparison.Ordinal));

        // Negative: changing a non-date OpenSchema(16) column (92[0].1[2].0 PROCEDURE_NAME "QSel") must still fail.
        Capture wrongName = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv && inv.ProgramPath == "92[0].1[2].0")
            {
                return inv with { Result = Bstr("QOther") };
            }
            return ev;
        });
        ComparisonRecord wrongVerdict = CallTraceComparison.Compare(
            "r-q111-wrong-name", "oracle", oracle, "cand", wrongName, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Mismatched, wrongVerdict.Status);
    }

    [Fact]
    public void R_q_fmt_sort_query_props_real_record_DateCreated_LastUpdated_normalize_and_non_date_props_stay_strict()
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), QFmtSortQueryPropsRelPath));
        Capture oracle = Assert.IsType<Capture>(record.Capture);
        int shiftedCount = 0;
        Capture candidate = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv && inv.Result is { Vt: 7 } res)
            {
                shiftedCount++;
                return inv with { Result = ShiftDate(res, 2.5) };
            }
            return ev;
        });
        Assert.Equal(16, shiftedCount);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-q-fmt-sort-qprops", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Contains(traceVerdict.Notes, n => n.Contains($"{CallTraceComparison.LiveClockValuesNormalization}: normalized 16 run-created DAO DateCreated/LastUpdated", StringComparison.Ordinal));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "r-q-fmt-sort-qprops", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);

        // Negative: mutating a non-date DAO Property (65[0].5[0].2 Name "Q1") must still fail.
        Capture wrongProp = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv && inv.ProgramPath == "65[0].5[0].2")
            {
                return inv with { Result = Bstr("Q9") };
            }
            return ev;
        });
        ComparisonRecord wrongVerdict = CallTraceComparison.Compare(
            "r-q-fmt-sort-qprops-wrong", "oracle", oracle, "cand", wrongProp, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Mismatched, wrongVerdict.Status);
    }

    [Fact]
    public void R_ado_1b_fields_meta_expressions_real_record_Now_column_normalizes_while_CDate0_and_date_literal_stay_strict()
    {
        EvidenceRecord record = EvidenceJson.Read<EvidenceRecord>(Path.Combine(RepoRoot(), AdoFieldsMetaExprRelPath));
        Capture oracle = Assert.IsType<Capture>(record.Capture);
        int shiftedNow = 0;
        Capture candidate = CloneAsCandidateWithEventMap(oracle, ev =>
        {
            if (ev is InvokeEvent inv && inv.ProgramPath is "21[0].1[17].0" or "38[0].1[17].0" && inv.Result is { Vt: 7 } res)
            {
                shiftedNow++;
                return inv with { Result = ShiftDate(res, 3.1) };
            }
            return ev;
        });
        Assert.Equal(2, shiftedNow);

        ComparisonRecord traceVerdict = CallTraceComparison.Compare(
            "r-ado-1b-now", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.Rule);
        Assert.Equal(ComparisonStatus.Matched, traceVerdict.Status);
        Assert.Contains(traceVerdict.Notes, n => n.Contains($"{CallTraceComparison.LiveClockValuesNormalization}: normalized 2 SQL SELECT Now()", StringComparison.Ordinal));

        ComparisonRecord structuralVerdict = CallTraceComparison.Compare(
            "r-ado-1b-now", "oracle", oracle, "cand", candidate, CalcDbModule, CallTraceComparison.StructuralRule);
        Assert.Equal(ComparisonStatus.Matched, structuralVerdict.Status);

        // Negative 1: mutating CDate(0) AS e11 (21[0].1[10].0) must stay strictly Mismatched.
        Capture wrongCDate0 = CloneAsCandidateWithEventMap(oracle, ev =>
            ev is InvokeEvent inv && inv.ProgramPath == "21[0].1[10].0"
                ? inv with { Result = DateVal(46344.5) }
                : ev);
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("r-ado-1b-cdate0", "oracle", oracle, "cand", wrongCDate0, CalcDbModule, CallTraceComparison.Rule).Status);

        // Negative 2: mutating #2024-01-02# AS e16 (21[0].1[15].0) must stay strictly Mismatched.
        Capture wrongLiteralDate = CloneAsCandidateWithEventMap(oracle, ev =>
            ev is InvokeEvent inv && inv.ProgramPath == "21[0].1[15].0"
                ? inv with { Result = DateVal(45294.0) }
                : ev);
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("r-ado-1b-litdate", "oracle", oracle, "cand", wrongLiteralDate, CalcDbModule, CallTraceComparison.Rule).Status);
    }

    [Fact]
    public void Fixed_fixture_OpenSchema_and_DAO_DateCreated_without_catalog_creation_stay_strict()
    {
        // No earlier CreateDatabase / DDL CREATE in capture -> OpenSchema(16) DATE_CREATED must NOT normalize.
        CaptureEvent[] MakeOpenSchemaEvents(double dateValue) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "cn", Member = "OpenSchema", Flags = 1,
                Args = [new CapturedValue { Vt = 3, Integer = "16" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "_Recordset", TypeIid = AdoRecordsetIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Fields", TypeIid = AdoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "fl", Member = "Item", Flags = 3,
                Args = [new CapturedValue { Vt = 3, Integer = "6" }],
                InvokeHresult = "0x00000000", Bind = "f",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Field", TypeIid = AdoFieldIid },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "f", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000",
                Result = DateVal(dateValue),
            },
        ];

        Capture oracle = MakeCapture(@"C:\o", null, MakeOpenSchemaEvents(46382.5));
        Capture cand = MakeCapture(@"C:\c", "calcdb", MakeOpenSchemaEvents(46383.5));
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("fixed-openschema", "o", oracle, "c", cand, CalcDbModule).Status);

        // No earlier CreateDatabase / DDL CREATE -> DAO Property("DateCreated") must NOT normalize.
        CaptureEvent[] MakeDaoPropEvents(double dateValue) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "qp", Member = "Item", Flags = 3,
                Args = [Bstr("DateCreated")],
                InvokeHresult = "0x00000000", Bind = "pp",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Property", TypeIid = DaoPropertyIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "pp", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000",
                Result = DateVal(dateValue),
            },
        ];

        Capture daoOracle = MakeCapture(@"C:\o", null, MakeDaoPropEvents(46382.5));
        Capture daoCand = MakeCapture(@"C:\c", "calcdb", MakeDaoPropEvents(46383.5));
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("fixed-dao-prop", "o", daoOracle, "c", daoCand, CalcDbModule).Status);
    }

    [Fact]
    public void Invalid_or_non_date_candidate_values_on_live_clock_slots_stay_strict()
    {
        CaptureEvent[] MakeRunCreatedOpenSchema(string attemptDir, CapturedValue dateResult) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\t.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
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
                Args = [Bstr("Provider=Microsoft.ACE.OLEDB.12.0;Data Source=" + attemptDir + @"\t.accdb")],
                InvokeHresult = "0x00000000",
                Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "cn", Member = "OpenSchema", Flags = 1,
                Args = [new CapturedValue { Vt = 3, Integer = "16" }],
                InvokeHresult = "0x00000000", Bind = "rs",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "_Recordset", TypeIid = AdoRecordsetIid },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Fields", TypeIid = AdoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 6, ProgramPath = "6", Target = "fl", Member = "Item", Flags = 3,
                Args = [Bstr("DATE_CREATED")],
                InvokeHresult = "0x00000000", Bind = "f",
                Result = new CapturedValue { Vt = 9, Identity = "u5", TypeName = "Field", TypeIid = AdoFieldIid },
            },
            new InvokeEvent
            {
                Seq = 7, ProgramPath = "7", Target = "f", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000",
                Result = dateResult,
            },
        ];

        Capture oracle = MakeCapture(@"C:\o", null, MakeRunCreatedOpenSchema(@"C:\o", DateVal(46382.5)));

        // Positive control: a valid modern VT_DATE on the same capture matches cleanly.
        Capture validCand = MakeCapture(@"C:\c", "calcdb", MakeRunCreatedOpenSchema(@"C:\c", DateVal(46383.5)));
        Assert.Equal(ComparisonStatus.Matched,
            CallTraceComparison.Compare("valid-date", "o", oracle, "c", validCand, CalcDbModule).Status);

        // VT_NULL, VT_DATE 0 (1899-12-30), pre-2000 VT_DATE (1999-12-31 = 36525.0), and VT_BSTR must ALL fail at step 7.
        CapturedValue[] invalidCandidates = [NullVal(), DateVal(0.0), DateVal(36525.0), Bstr("2026-12-27")];
        foreach (CapturedValue bad in invalidCandidates)
        {
            Capture cand = MakeCapture(@"C:\c", "calcdb", MakeRunCreatedOpenSchema(@"C:\c", bad));
            ComparisonRecord verdict = CallTraceComparison.Compare("invalid-date", "o", oracle, "c", cand, CalcDbModule);
            Assert.Equal(ComparisonStatus.Mismatched, verdict.Status);
            Assert.NotNull(verdict.FirstDifference);
            Assert.StartsWith("7 ", verdict.FirstDifference!.Path, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OpenSchema_20_GetRows_live_clock_dates_and_direct_TableDef_DateCreated_normalize_on_run_created_db()
    {
        CaptureEvent[] MakeEvents(string attemptDir, string tableName, double createdOa, double modifiedOa, double tdDateCreatedOa)
        {
            CapturedValue[] row =
            [
                NullVal(), NullVal(), Bstr(tableName), Bstr("TABLE"),
                NullVal(), NullVal(), NullVal(),
                DateVal(createdOa), DateVal(modifiedOa),
            ];
            return
            [
                new InvokeEvent
                {
                    Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                    Args = [Bstr(attemptDir + @"\t.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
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
                    Args = [Bstr("Provider=Microsoft.ACE.OLEDB.12.0;Data Source=" + attemptDir + @"\t.accdb")],
                    InvokeHresult = "0x00000000",
                    Result = new CapturedValue { Vt = 0 },
                },
                new InvokeEvent
                {
                    Seq = 4, ProgramPath = "4", Target = "cn", Member = "OpenSchema", Flags = 1,
                    Args = [new CapturedValue { Vt = 3, Integer = "20" }],
                    InvokeHresult = "0x00000000", Bind = "rs",
                    Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "_Recordset", TypeIid = AdoRecordsetIid },
                },
                new InvokeEvent
                {
                    Seq = 5, ProgramPath = "5", Target = "rs", Member = "GetRows", Flags = 1,
                    Args = [new CapturedValue { Vt = 3, Integer = "10" }],
                    InvokeHresult = "0x00000000",
                    Result = new CapturedValue
                    {
                        Vt = 8204,
                        Array = new ArrayValue(12, [new ArrayBound(0, 9), new ArrayBound(0, 1)])
                        {
                            ElementOrder = "dim1-fastest",
                            Elements = row,
                        },
                    },
                },
                new InvokeEvent
                {
                    Seq = 6, ProgramPath = "6", Target = "db", Member = "TableDefs", Flags = 2, Args = [],
                    InvokeHresult = "0x00000000", Bind = "tds",
                    Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "TableDefs", TypeIid = DaoTableDefsIid },
                },
                new InvokeEvent
                {
                    Seq = 7, ProgramPath = "7", Target = "tds", Member = "Item", Flags = 3,
                    Args = [Bstr("T")],
                    InvokeHresult = "0x00000000", Bind = "td",
                    Result = new CapturedValue { Vt = 9, Identity = "u5", TypeName = "_TableDef", TypeIid = DaoTableDefIid },
                },
                new InvokeEvent
                {
                    Seq = 8, ProgramPath = "8", Target = "td", Member = "DateCreated", Flags = 2, Args = [],
                    InvokeHresult = "0x00000000",
                    Result = DateVal(tdDateCreatedOa),
                },
            ];
        }

        Capture oracle = MakeCapture(@"C:\o", null, MakeEvents(@"C:\o", "T", 46382.5, 46382.5, 46382.5));
        Capture candMatch = MakeCapture(@"C:\c", "calcdb", MakeEvents(@"C:\c", "T", 46383.25, 46383.25, 46383.25));
        ComparisonRecord matched = CallTraceComparison.Compare("getrows-and-td", "o", oracle, "c", candMatch, CalcDbModule);
        Assert.Equal(ComparisonStatus.Matched, matched.Status);
        Assert.Contains(matched.Notes, n => n.Contains($"{CallTraceComparison.LiveClockValuesNormalization}: normalized 2 run-created OpenSchema", StringComparison.Ordinal));
        Assert.Contains(matched.Notes, n => n.Contains($"{CallTraceComparison.LiveClockValuesNormalization}: normalized 1 run-created DAO DateCreated/LastUpdated", StringComparison.Ordinal));

        // Negative: non-date column TABLE_NAME mismatch must still fail at step 5.
        Capture candWrongName = MakeCapture(@"C:\c", "calcdb", MakeEvents(@"C:\c", "Other", 46383.25, 46383.25, 46383.25));
        ComparisonRecord wrongName = CallTraceComparison.Compare("getrows-wrong-name", "o", oracle, "c", candWrongName, CalcDbModule);
        Assert.Equal(ComparisonStatus.Mismatched, wrongName.Status);
        Assert.NotNull(wrongName.FirstDifference);
        Assert.StartsWith("5 ", wrongName.FirstDifference!.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Gate4_Union_reused_Fields_shadowed_Now_mixed_db_and_Field_custom_property_stay_strict()
    {
        // 1. Finding 1: UNION query with Now() in leg 1 and deterministic date in leg 2 must stay Mismatched.
        CaptureEvent[] MakeSqlNowCapture(string sql, CapturedValue itemArg, double dateValue) =>
        [
            new CreateEvent
            {
                Seq = 1, ProgramPath = "1", ProgId = "ADODB.Recordset", Clsid = "{00000535-0000-0010-8000-00AA006D2EA4}",
                ClsidFromProgIdHresult = "0x00000000", CoCreateInstanceHresult = "0x00000000", Bind = "rs",
                Object = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "_Recordset", TypeIid = AdoRecordsetIid },
                Registration = new RegistrationView("test"),
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "rs", Member = "Open", Flags = 1,
                Args = [Bstr(sql)],
                InvokeHresult = "0x00000000",
                Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Fields", TypeIid = AdoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "fl", Member = "Item", Flags = 3,
                Args = [itemArg],
                InvokeHresult = "0x00000000", Bind = "f",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Field", TypeIid = AdoFieldIid },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "f", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000",
                Result = DateVal(dateValue),
            },
        ];

        string unionSql = "SELECT Now() AS d FROM T UNION ALL SELECT #2024-01-02# AS d FROM T";
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("union-now", "o",
                MakeCapture(@"C:\o", null, MakeSqlNowCapture(unionSql, new CapturedValue { Vt = 3, Integer = "0" }, 45293.0)),
                "c",
                MakeCapture(@"C:\c", "calcdb", MakeSqlNowCapture(unionSql, new CapturedValue { Vt = 3, Integer = "0" }, 45294.0)),
                CalcDbModule).Status);

        // 2. Finding 4: duplicate alias shadowing and wildcard shadowing must stay Mismatched on Fields.Item("d").
        string dupAliasSql = "SELECT #2024-01-02# AS d, Now() AS d FROM T";
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("shadowed-alias", "o",
                MakeCapture(@"C:\o", null, MakeSqlNowCapture(dupAliasSql, Bstr("d"), 45293.0)),
                "c",
                MakeCapture(@"C:\c", "calcdb", MakeSqlNowCapture(dupAliasSql, Bstr("d"), 45294.0)),
                CalcDbModule).Status);

        string wildcardSql = "SELECT *, Now() AS d FROM T";
        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("wildcard-alias", "o",
                MakeCapture(@"C:\o", null, MakeSqlNowCapture(wildcardSql, Bstr("d"), 45293.0)),
                "c",
                MakeCapture(@"C:\c", "calcdb", MakeSqlNowCapture(wildcardSql, Bstr("d"), 45294.0)),
                CalcDbModule).Status);

        // 3. Finding 2: holding Fields across rs.Close() + rs.Open(deterministic SQL) must invalidate stale Now() state.
        CaptureEvent[] MakeReusedFieldsCapture(double secondDateValue) =>
        [
            new CreateEvent
            {
                Seq = 1, ProgramPath = "1", ProgId = "ADODB.Recordset", Clsid = "{00000535-0000-0010-8000-00AA006D2EA4}",
                ClsidFromProgIdHresult = "0x00000000", CoCreateInstanceHresult = "0x00000000", Bind = "rs",
                Object = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "_Recordset", TypeIid = AdoRecordsetIid },
                Registration = new RegistrationView("test"),
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "rs", Member = "Open", Flags = 1,
                Args = [Bstr("SELECT Now() AS d FROM T")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "rs", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fl",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Fields", TypeIid = AdoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "rs", Member = "Close", Flags = 1, Args = [],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "rs", Member = "Open", Flags = 1,
                Args = [Bstr("SELECT #2024-01-02# AS d FROM T")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 6, ProgramPath = "6", Target = "fl", Member = "Item", Flags = 3,
                Args = [new CapturedValue { Vt = 3, Integer = "0" }],
                InvokeHresult = "0x00000000", Bind = "f",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Field", TypeIid = AdoFieldIid },
            },
            new InvokeEvent
            {
                Seq = 7, ProgramPath = "7", Target = "f", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000",
                Result = DateVal(secondDateValue),
            },
        ];

        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("reused-fields-after-close", "o",
                MakeCapture(@"C:\o", null, MakeReusedFieldsCapture(45293.0)),
                "c",
                MakeCapture(@"C:\c", "calcdb", MakeReusedFieldsCapture(45294.0)),
                CalcDbModule).Status);

        // 4. Finding 3: mixed multi-DB capture (scratch created, fixed opened with draft CreateTableDef + unnamed CreateQueryDef(""))
        // must NOT normalize fixed.accdb OpenSchema(16) DATE_CREATED.
        CaptureEvent[] MakeMixedDbCapture(string attemptDir, double fixedDateValue) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\work\scratch.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "dbScratch",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "eng", Member = "OpenDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\inputs\fixed.accdb")],
                InvokeHresult = "0x00000000", Bind = "dbFixed",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "dbFixed", Member = "CreateTableDef", Flags = 1,
                Args = [Bstr("Unappended")],
                InvokeHresult = "0x00000000", Bind = "tdDraft",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "_TableDef", TypeIid = DaoTableDefIid },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "dbFixed", Member = "CreateQueryDef", Flags = 1,
                Args = [Bstr(""), Bstr("SELECT 1")],
                InvokeHresult = "0x00000000", Bind = "qdTemp",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "_QueryDef", TypeIid = DaoQueryDefIid },
            },
            new CreateEvent
            {
                Seq = 5, ProgramPath = "5", ProgId = "ADODB.Connection", Clsid = "{00000514-0000-0010-8000-00AA006D2EA4}",
                ClsidFromProgIdHresult = "0x00000000", CoCreateInstanceHresult = "0x00000000", Bind = "cnFixed",
                Object = new CapturedValue { Vt = 9, Identity = "u5", TypeName = "_Connection", TypeIid = AdoConnectionIid },
                Registration = new RegistrationView("test"),
            },
            new InvokeEvent
            {
                Seq = 6, ProgramPath = "6", Target = "cnFixed", Member = "Open", Flags = 1,
                Args = [Bstr("Provider=Microsoft.ACE.OLEDB.12.0;Data Source=" + attemptDir + @"\inputs\fixed.accdb")],
                InvokeHresult = "0x00000000", Result = new CapturedValue { Vt = 0 },
            },
            new InvokeEvent
            {
                Seq = 7, ProgramPath = "7", Target = "cnFixed", Member = "OpenSchema", Flags = 1,
                Args = [new CapturedValue { Vt = 3, Integer = "16" }],
                InvokeHresult = "0x00000000", Bind = "rsFixed",
                Result = new CapturedValue { Vt = 9, Identity = "u6", TypeName = "_Recordset", TypeIid = AdoRecordsetIid },
            },
            new InvokeEvent
            {
                Seq = 8, ProgramPath = "8", Target = "rsFixed", Member = "Fields", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "flFixed",
                Result = new CapturedValue { Vt = 9, Identity = "u7", TypeName = "Fields", TypeIid = AdoFieldsIid },
            },
            new InvokeEvent
            {
                Seq = 9, ProgramPath = "9", Target = "flFixed", Member = "Item", Flags = 3,
                Args = [new CapturedValue { Vt = 3, Integer = "6" }],
                InvokeHresult = "0x00000000", Bind = "fFixed",
                Result = new CapturedValue { Vt = 9, Identity = "u8", TypeName = "Field", TypeIid = AdoFieldIid },
            },
            new InvokeEvent
            {
                Seq = 10, ProgramPath = "10", Target = "fFixed", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Result = DateVal(fixedDateValue),
            },
        ];

        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("mixed-db-fixed", "o",
                MakeCapture(@"C:\o", null, MakeMixedDbCapture(@"C:\o", 46382.5)),
                "c",
                MakeCapture(@"C:\c", "calcdb", MakeMixedDbCapture(@"C:\c", 46383.5)),
                CalcDbModule).Status);

        // 5. Finding 6: custom DAO Property("DateCreated") on a Field (not _TableDef/_QueryDef/Document) stays Mismatched.
        CaptureEvent[] MakeFieldCustomPropCapture(string attemptDir, double customDateValue) =>
        [
            new InvokeEvent
            {
                Seq = 1, ProgramPath = "1", Target = "eng", Member = "CreateDatabase", Flags = 1,
                Args = [Bstr(attemptDir + @"\t.accdb"), Bstr(";LANGID=0x0409;CP=1252;COUNTRY=0"), new CapturedValue { Vt = 3, Integer = "128" }],
                InvokeHresult = "0x00000000", Bind = "db",
                Result = new CapturedValue { Vt = 9, Identity = "u1", TypeName = "Database", TypeIid = DaoDatabaseIid },
            },
            new InvokeEvent
            {
                Seq = 2, ProgramPath = "2", Target = "flds", Member = "Item", Flags = 3,
                Args = [Bstr("C1")],
                InvokeHresult = "0x00000000", Bind = "fld",
                Result = new CapturedValue { Vt = 9, Identity = "u2", TypeName = "Field3", TypeIid = DaoField3Iid },
            },
            new InvokeEvent
            {
                Seq = 3, ProgramPath = "3", Target = "fld", Member = "Properties", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Bind = "fprops",
                Result = new CapturedValue { Vt = 9, Identity = "u3", TypeName = "Properties", TypeIid = DaoPropertiesIid },
            },
            new InvokeEvent
            {
                Seq = 4, ProgramPath = "4", Target = "fprops", Member = "Item", Flags = 3,
                Args = [Bstr("DateCreated")],
                InvokeHresult = "0x00000000", Bind = "fp",
                Result = new CapturedValue { Vt = 9, Identity = "u4", TypeName = "Property", TypeIid = DaoPropertyIid },
            },
            new InvokeEvent
            {
                Seq = 5, ProgramPath = "5", Target = "fp", Member = "Value", Flags = 2, Args = [],
                InvokeHresult = "0x00000000", Result = DateVal(customDateValue),
            },
        ];

        Assert.Equal(ComparisonStatus.Mismatched,
            CallTraceComparison.Compare("field-custom-datecreated", "o",
                MakeCapture(@"C:\o", null, MakeFieldCustomPropCapture(@"C:\o", 46382.5)),
                "c",
                MakeCapture(@"C:\c", "calcdb", MakeFieldCustomPropCapture(@"C:\c", 46383.5)),
                CalcDbModule).Status);
    }
}
