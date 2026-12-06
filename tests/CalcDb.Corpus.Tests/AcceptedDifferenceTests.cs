using CalcDb.Evidence;

namespace CalcDb.Corpus.Tests;

/// <summary>
/// calls.trace revision 7, accepted difference <c>ado-apartment</c> (owner, 2026-11-20; II-13 §18, R-ACT-1 ACT-THREAD):
/// CalcDb's apartment-threaded ADO does not answer the free-threaded marshaler ACE's ADO aggregates. The answers for the
/// marshaling and proxy interfaces of ADO objects are set aside and reported; everything else is compared as before.
/// </summary>
public sealed class AcceptedDifferenceTests
{
    private const string IMarshal = "{00000003-0000-0000-C000-000000000046}";
    private const string IDispatch = "{00020400-0000-0000-C000-000000000046}";
    private const string CalcDbModule = "CalcDb.dll";

    private static Capture Run(string dir, string progId, string marshal, string dispatch, string? implementation, string? closeHresult = null)
    {
        var events = new List<CaptureEvent>
        {
            new CreateEvent
            {
                Seq = 1, ProgramPath = "0", ProgId = progId, ClsidFromProgIdHresult = "0x00000000", CoCreateInstanceHresult = "0x00000000", Bind = "cn",
                Registration = (RegistrationView)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RegistrationView)),
            },
            new InterfacesEvent { Seq = 2, ProgramPath = "1", Target = "cn", Results = new Dictionary<string, string> { [IMarshal] = marshal, [IDispatch] = dispatch } },
        };
        if (closeHresult is not null)
        {
            events.Add(new InvokeEvent { Seq = 3, ProgramPath = "2", Target = "cn", Member = "Close", Flags = 1, Args = [], InvokeHresult = closeHresult });
        }
        events.Add(new ModulesEvent { Seq = 9, ProgramPath = "9", Label = "end", Complete = true, BytesNeeded = 8, BytesProvided = 8, ModulePaths = implementation is null ? [] : [@"C:\deploy\" + CalcDbModule], Identities = [] });
        return new()
        {
            AttemptId = dir + ".a1",
            WorkerGeneration = 1,
            QuestionKey = "qk1-synthetic",
            Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
                with { AttemptDirectory = @"C:\runs\" + dir, Implementation = implementation },
            Events = events,
            Artifacts = [],
            Execution = "ReturnedSuccess",
            CaptureErrors = [],
        };
    }

    private static ComparisonRecord Compare(Capture ace, Capture calcDb) => CallTraceComparison.Compare("case", "ace", ace, "calcdb", calcDb, CalcDbModule);

    [Fact]
    public void An_ADO_object_without_the_free_threaded_marshaler_is_an_accepted_difference_with_a_note()
    {
        ComparisonRecord r = Compare(Run("ace", "ADODB.Command", "0x00000000", "0x00000000", null), Run("calcdb", "ADODB.Command", "0x80004002", "0x00000000", "calcdb"));
        Assert.Equal(ComparisonStatus.AcceptedDifference, r.Status);
        Assert.Empty(r.Differences);
        Assert.Contains(r.Notes, n => n.Contains(CallTraceComparison.AdoApartment, StringComparison.Ordinal) && n.Contains(IMarshal, StringComparison.Ordinal));
    }

    [Fact]
    public void A_DAO_object_with_the_same_difference_still_mismatches()
    {
        ComparisonRecord r = Compare(Run("ace", "DAO.DBEngine.120", "0x00000000", "0x00000000", null), Run("calcdb", "DAO.DBEngine.120", "0x80004002", "0x00000000", "calcdb"));
        Assert.Equal(ComparisonStatus.Mismatched, r.Status);
    }

    [Fact]
    public void Another_interface_of_the_same_event_and_later_calls_are_still_compared()
    {
        ComparisonRecord other = Compare(Run("ace", "ADODB.Connection", "0x00000000", "0x00000000", null), Run("calcdb", "ADODB.Connection", "0x80004002", "0x80004002", "calcdb"));
        Assert.Equal(ComparisonStatus.Mismatched, other.Status);
        Assert.Contains(IDispatch, other.FirstDifference!.Path, StringComparison.Ordinal);
        ComparisonRecord later = Compare(Run("ace", "ADODB.Connection", "0x00000000", "0x00000000", null, "0x00000000"), Run("calcdb", "ADODB.Connection", "0x80004002", "0x00000000", "calcdb", "0x80020009"));
        Assert.Equal(ComparisonStatus.Mismatched, later.Status);
        Assert.Equal("call", later.FirstDifference!.Kind);
        Assert.Contains(later.Notes, n => n.Contains(CallTraceComparison.AdoApartment, StringComparison.Ordinal));
    }

    [Fact]
    public void Two_native_runs_have_no_accepted_difference()
    {
        ComparisonRecord r = CallTraceComparison.Compare("case", "fresh", Run("fresh", "ADODB.Command", "0x00000000", "0x00000000", null), "reused", Run("reused", "ADODB.Command", "0x80004002", "0x00000000", null), candidateModule: null);
        Assert.Equal(ComparisonStatus.Mismatched, r.Status);
    }

    private static Capture ActivationRun(
        string dir,
        string progClass,
        string iid,
        bool marshalSucceeded,
        string? implementation,
        bool includeExplicitRelease = false,
        bool includeInvokeOnMarshal = false)
    {
        var events = new List<CaptureEvent>
        {
            new ActivationEvent
            {
                Seq = 1,
                ProgramPath = "0",
                Route = "cocreate",
                Class = progClass,
                Clsid = "{00000514-0000-0010-8000-00AA006D2EA4}",
                ClsCtx = 1,
                Iid = iid,
                Aggregate = false,
                Steps = marshalSucceeded
                    ? ["CLSIDFromProgID 0x00000000", "CoCreateInstance 0x00000000", "QueryInterface(IDispatch) 0x00000000", "Release 1"]
                    : ["CLSIDFromProgID 0x00000000", "CoCreateInstance 0x80004002"],
                Object = marshalSucceeded ? new CapturedValue { Vt = 9, Object = "c5", Identity = "u1", TypeName = "_Connection" } : null,
                Bind = marshalSucceeded ? "c5" : null,
            },
            new ActivationEvent
            {
                Seq = 2,
                ProgramPath = "1",
                Route = "cocreate",
                Class = "ADODB.Connection",
                Clsid = "{00000514-0000-0010-8000-00AA006D2EA4}",
                ClsCtx = 23,
                Iid = IDispatch,
                Aggregate = false,
                Steps = ["CLSIDFromProgID 0x00000000", "CoCreateInstance 0x00000000", "QueryInterface(IDispatch) 0x00000000", "Release 1"],
                Object = new CapturedValue { Vt = 9, Object = "c7", Identity = marshalSucceeded ? "u2" : "u1", TypeName = "_Connection" },
                Bind = "c7",
            },
        };
        int seq = 3;
        if (includeInvokeOnMarshal)
        {
            events.Add(marshalSucceeded
                ? new InvokeEvent { Seq = seq++, ProgramPath = "2", Target = "c5", Member = "Version", Flags = 2, Args = [], InvokeHresult = "0x00000000" }
                : new SkippedEvent { Seq = seq++, ProgramPath = "2", Reason = "Target 'c5' is not bound." });
        }
        if (includeExplicitRelease)
        {
            events.Add(marshalSucceeded
                ? new ReleaseEvent { Seq = seq++, ProgramPath = "3", Target = "c5", ReturnedCount = 0, Implicit = false }
                : new SkippedEvent { Seq = seq++, ProgramPath = "3", Reason = "Release of unbound 'c5'." });
        }
        events.Add(new ReleaseEvent { Seq = seq++, ProgramPath = "end", Target = "c7", ReturnedCount = 0, Implicit = true });
        if (!includeExplicitRelease && marshalSucceeded)
        {
            events.Add(new ReleaseEvent { Seq = seq++, ProgramPath = "end", Target = "c5", ReturnedCount = 0, Implicit = true });
        }
        events.Add(new ModulesEvent
        {
            Seq = seq,
            ProgramPath = "end",
            Label = "end",
            Complete = true,
            BytesNeeded = 8,
            BytesProvided = 8,
            ModulePaths = implementation is null ? [] : [@"C:\deploy\" + CalcDbModule],
            Identities = [],
        });
        return new()
        {
            AttemptId = dir + ".a1",
            WorkerGeneration = 1,
            QuestionKey = "qk1-synthetic",
            Environment = ((EnvironmentReceipt)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(EnvironmentReceipt)))
                with { AttemptDirectory = @"C:\runs\" + dir, Implementation = implementation },
            Events = events,
            Artifacts = [],
            Execution = "ReturnedSuccess",
            CaptureErrors = [],
        };
    }

    [Fact]
    public void Direct_ADO_CoCreateInstance_IMarshal_with_implicit_release_is_accepted_and_preserves_subsequent_identities()
    {
        ComparisonRecord r = Compare(
            ActivationRun("ace", "ADODB.Connection", IMarshal, marshalSucceeded: true, implementation: null),
            ActivationRun("calcdb", "ADODB.Connection", IMarshal, marshalSucceeded: false, implementation: "calcdb"));
        Assert.Equal(ComparisonStatus.AcceptedDifference, r.Status);
        Assert.Empty(r.Differences);
        Assert.Contains(r.Notes, n => n.Contains(CallTraceComparison.AdoApartment, StringComparison.Ordinal) && n.Contains(IMarshal, StringComparison.Ordinal));
    }

    [Fact]
    public void Direct_ADO_CoCreateInstance_IMarshal_with_explicit_release_is_accepted_while_later_use_still_mismatches()
    {
        ComparisonRecord explicitRel = Compare(
            ActivationRun("ace", "ADODB.Recordset", IMarshal, marshalSucceeded: true, implementation: null, includeExplicitRelease: true),
            ActivationRun("calcdb", "ADODB.Recordset", IMarshal, marshalSucceeded: false, implementation: "calcdb", includeExplicitRelease: true));
        Assert.Equal(ComparisonStatus.AcceptedDifference, explicitRel.Status);
        Assert.Empty(explicitRel.Differences);

        ComparisonRecord laterUse = Compare(
            ActivationRun("ace", "ADODB.Connection", IMarshal, marshalSucceeded: true, implementation: null, includeInvokeOnMarshal: true),
            ActivationRun("calcdb", "ADODB.Connection", IMarshal, marshalSucceeded: false, implementation: "calcdb", includeInvokeOnMarshal: true));
        Assert.Equal(ComparisonStatus.Mismatched, laterUse.Status);
        Assert.Contains(laterUse.Notes, n => n.Contains(CallTraceComparison.AdoApartment, StringComparison.Ordinal));
    }

    [Fact]
    public void Direct_DAO_and_two_native_runs_CoCreateInstance_IMarshal_differences_still_mismatch()
    {
        ComparisonRecord dao = Compare(
            ActivationRun("ace", "DAO.DBEngine.120", IMarshal, marshalSucceeded: true, implementation: null),
            ActivationRun("calcdb", "DAO.DBEngine.120", IMarshal, marshalSucceeded: false, implementation: "calcdb"));
        Assert.Equal(ComparisonStatus.Mismatched, dao.Status);

        ComparisonRecord native = CallTraceComparison.Compare(
            "case",
            "fresh",
            ActivationRun("fresh", "ADODB.Connection", IMarshal, marshalSucceeded: true, implementation: null),
            "reused",
            ActivationRun("reused", "ADODB.Connection", IMarshal, marshalSucceeded: false, implementation: null),
            candidateModule: null);
        Assert.Equal(ComparisonStatus.Mismatched, native.Status);
    }
}
