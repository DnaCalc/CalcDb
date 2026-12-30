using System.Diagnostics;
using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using CalcDb.Evidence;
using CalcDb.Oracle.Worker;

namespace CalcDb.Perf;

/// <summary>
/// One sample in its own new process (II-15 §29 F-204 "New process"): copy the fixture to a new path, activate the
/// implementation (ACE through the machine registration, CalcDb through its compatibility manifest and the host
/// bootstrap, as the oracle worker does), open with IDispatch, run the case's passes on its surface with raw QPC
/// readings around each, read CalcDb's cost counters outside every timed interval, close, and write the sample.
/// Open and Close use IDispatch on every surface; only the pass body uses the case's surface.
/// </summary>
internal static unsafe class SampleRun
{
    public static int Run(Options o)
    {
        string casePath = o.Require("case");
        PerformanceCase c = ReadCase(casePath);
        string variant = o.Require("variant");
        string implementation = variant.Split('~')[0];
        string outPath = o.Require("out");
        string repo = Program.RepositoryRoot();
        _ = Native.QueryPerformanceFrequency(out long frequency);
        long processStart = Process.GetCurrentProcess().StartTime.ToUniversalTime().Ticks;
        var passes = new List<Pass>();
        FixtureCopy? copy = null;
        Interval? open = null, acquire = null, close = null;
        Shape? shape = null;
        RunConfiguration? config = null;
        string outcome = "completed";
        string? failure = null;
        string? workDir = null;
        CandidateDeployment? candidate = null;
        nint engine = 0, db = 0, dbTyped = 0, rs = 0, rsTyped = 0, field = 0, fields = 0, qdfs = 0, qdf = 0, qdfTyped = 0;
        nint adoConn = 0, adoRs = 0;
        nint sqlBstr = 0;
        nint[] multiFields = [];
        nint[] multiFieldsTyped = [];
        int coHr = Native.CoInitializeEx(0, 2); // COINIT_APARTMENTTHREADED: the priority caller is one STA
        try
        {
            if (coHr < 0)
            {
                throw new InvalidOperationException("CoInitializeEx failed: " + Native.Hr(coHr));
            }
            workDir = Path.Combine(Path.GetTempPath(), "calcdb-perf", o.Require("run-id"), $"b{o.Require("block")}-p{o.Require("position")}");
            Directory.CreateDirectory(workDir);
            copy = CopyFixture(repo, c.Fixture, workDir, out long actualFileLength);
            if (implementation == "calcdb")
            {
                string deployment = Path.GetFullPath(o.Get("deployment") ?? Path.Combine(repo, "artifacts", "native"));
                string module = Path.Combine(deployment, "CalcDb.dll");
                var errors = new List<string>();
                candidate = CandidateDeployment.Activate(new ImplementationSelection("calcdb-local", deployment, Hashing.Sha256File(module)), errors);
                if (candidate is null)
                {
                    throw new InvalidOperationException(string.Join(" ", errors));
                }
            }
            else if (implementation != "ace")
            {
                throw new InvalidDataException("unknown implementation " + implementation);
            }

            if (c.Body == "ado-getrows-getstring")
            {
                int hrAdo = Native.CLSIDFromProgID("ADODB.Connection", out Guid connClsid);
                hrAdo = hrAdo < 0 ? hrAdo : Native.CoCreateInstance(connClsid, 0, 1, Native.IidIDispatch, out adoConn);
                if (hrAdo < 0)
                {
                    throw new MeasuredCallException("create ADODB.Connection", hrAdo);
                }
                string connModule = Native.ModuleOfObject(adoConn) ?? "(unknown)";
                VerifyAdoProvenance(implementation, "ADODB.Connection", connModule);
                config = Configuration(implementation, connModule, o.Get("desktop") ?? "unknown");

                long t0Ado = Native.Qpc();
                string connStr = $"Provider=Microsoft.ACE.OLEDB.12.0;Data Source={copy.Destination};Mode=Read;";
                InvokeVoidArgs(adoConn, "Open", [Bstr(connStr)]);
                long t1Ado = Native.Qpc();
                open = new Interval(t0Ado, t1Ado);

                t0Ado = Native.Qpc();
                int hrRs = Native.CLSIDFromProgID("ADODB.Recordset", out Guid rsClsid);
                hrRs = hrRs < 0 ? hrRs : Native.CoCreateInstance(rsClsid, 0, 1, Native.IidIDispatch, out adoRs);
                if (hrRs < 0)
                {
                    throw new MeasuredCallException("create ADODB.Recordset", hrRs);
                }
                string rsModule = Native.ModuleOfObject(adoRs) ?? "(unknown)";
                VerifyAdoProvenance(implementation, "ADODB.Recordset", rsModule);
                AdoDispIds adoIds = AdoDispIds.Resolve(adoRs);
                sqlBstr = Native.SysAllocString(c.EffectiveSource);
                t1Ado = Native.Qpc();
                acquire = new Interval(t0Ado, t1Ado);

                if (c.PrePassDelayMs > 0)
                {
                    Thread.Sleep(c.PrePassDelayMs);
                }

                for (int p = 0; p < c.Passes; p++)
                {
                    CounterSnapshot before = CounterSnapshot.Read(implementation);
                    long start = Native.Qpc();
                    PassResult result = Bodies.RunAdoGetRowsGetString(adoRs, adoConn, sqlBstr, adoIds, c);
                    long end = Native.Qpc();
                    CounterSnapshot after = CounterSnapshot.Read(implementation);
                    passes.Add(new Pass(p, new Interval(start, end), result.Rows, result.Sink, result.TextUnits, result.Entries, result.Releases, CounterSnapshot.Vector(before, after)));
                }
                shape = new Shape(passes.Count > 0 ? passes[0].Rows : 0, 0, c.ColumnCount, actualFileLength, actualFileLength / 4096, c.RecordsetType);

                t0Ado = Native.Qpc();
                Release(ref adoRs);
                InvokeVoid(adoConn, "Close");
                Release(ref adoConn);
                t1Ado = Native.Qpc();
                close = new Interval(t0Ado, t1Ado);
            }
            else
            {
                int hr = Native.CLSIDFromProgID("DAO.DBEngine.120", out Guid clsid);
                hr = hr < 0 ? hr : Native.CoCreateInstance(clsid, 0, 1, Native.IidIDispatch, out engine);
                if (hr < 0)
                {
                    throw new MeasuredCallException("create DAO.DBEngine.120", hr);
                }
                string engineModule = Native.ModuleOfObject(engine) ?? "(unknown)";
                config = Configuration(implementation, engineModule, o.Get("desktop") ?? "unknown");

                long t0 = Native.Qpc();
                bool readOnly = c.Body != "edit-loop";
                db = InvokeObject(engine, "OpenDatabase", [Bstr(copy.Destination), Bool(false), Bool(readOnly)]);
                bool perPassOpen = c.Body is ("open-movelast-getrows" or "sql-open-drain" or "qdf-param-loop");
                if (!perPassOpen)
                {
                    rs = InvokeObject(db, "OpenRecordset", [Bstr(c.EffectiveSource), I4(c.RecordsetType)]);
                }
                long t1 = Native.Qpc();
                open = new Interval(t0, t1);

                int fieldType = 0, fieldSize = 0;
                if (c.Body is ("open-movelast-getrows" or "sql-open-drain"))
                {
                    t0 = Native.Qpc();
                    Check(Native.QueryInterface(db, VtableLane.IidDatabase, out dbTyped), "QueryInterface Database");
                    sqlBstr = Native.SysAllocString(c.EffectiveSource);
                    t1 = Native.Qpc();
                    acquire = new Interval(t0, t1);

                    if (c.PrePassDelayMs > 0)
                    {
                        Thread.Sleep(c.PrePassDelayMs);
                    }

                    for (int p = 0; p < c.Passes; p++)
                    {
                        CounterSnapshot before = CounterSnapshot.Read(implementation);
                        long start = Native.Qpc();
                        PassResult result = c.Body == "open-movelast-getrows"
                            ? Bodies.RunOpenMoveLastGetRows(dbTyped, sqlBstr, c)
                            : Bodies.RunSqlOpenDrain(dbTyped, sqlBstr, c);
                        long end = Native.Qpc();
                        CounterSnapshot after = CounterSnapshot.Read(implementation);
                        passes.Add(new Pass(p, new Interval(start, end), result.Rows, result.Sink, result.TextUnits, result.Entries, result.Releases, CounterSnapshot.Vector(before, after)));
                    }
                    shape = new Shape(passes.Count > 0 ? passes[0].Rows : 0, 0, c.ColumnCount, actualFileLength, actualFileLength / 4096, c.RecordsetType);

                    t0 = Native.Qpc();
                    Release(ref dbTyped);
                    InvokeVoid(db, "Close");
                    Release(ref db);
                    t1 = Native.Qpc();
                    close = new Interval(t0, t1);
                }
                else if (c.Body == "qdf-param-loop")
                {
                    t0 = Native.Qpc();
                    qdfs = InvokePropertyObject(db, "QueryDefs");
                    qdf = InvokeObject(qdfs, "Item", [Bstr(c.EffectiveSource)], Native.DispatchMethod | Native.DispatchPropertyGet);
                    Check(Native.QueryInterface(qdf, VtableLane.IidQueryDef, out qdfTyped), "QueryInterface QueryDef");
                    t1 = Native.Qpc();
                    acquire = new Interval(t0, t1);

                    if (c.PrePassDelayMs > 0)
                    {
                        Thread.Sleep(c.PrePassDelayMs);
                    }

                    for (int p = 0; p < c.Passes; p++)
                    {
                        CounterSnapshot before = CounterSnapshot.Read(implementation);
                        long start = Native.Qpc();
                        PassResult result = Bodies.RunQdfParamLoop(qdfTyped, c);
                        long end = Native.Qpc();
                        CounterSnapshot after = CounterSnapshot.Read(implementation);
                        passes.Add(new Pass(p, new Interval(start, end), result.Rows, result.Sink, result.TextUnits, result.Entries, result.Releases, CounterSnapshot.Vector(before, after)));
                    }
                    shape = new Shape(passes.Count > 0 ? passes[0].Rows : 0, 0, c.ColumnCount, actualFileLength, actualFileLength / 4096, c.RecordsetType);

                    t0 = Native.Qpc();
                    Release(ref qdfTyped);
                    Release(ref qdf);
                    Release(ref qdfs);
                    InvokeVoid(db, "Close");
                    Release(ref db);
                    t1 = Native.Qpc();
                    close = new Interval(t0, t1);
                }
                else if (c.Body == "row-loop-all-cols")
                {
                    t0 = Native.Qpc();
                    fields = InvokePropertyObject(rs, "Fields");
                    multiFields = new nint[c.ColumnCount];
                    multiFieldsTyped = new nint[c.ColumnCount];
                    for (int col = 0; col < c.ColumnCount; col++)
                    {
                        multiFields[col] = InvokeObject(fields, "Item", [new Variant { Vt = Native.VtI2, Int64 = col }], Native.DispatchMethod | Native.DispatchPropertyGet);
                    }
                    if (c.Surface == "native-vtable/x64")
                    {
                        Check(Native.QueryInterface(rs, VtableLane.IidRecordset, out rsTyped), "QueryInterface Recordset");
                        for (int col = 0; col < c.ColumnCount; col++)
                        {
                            Check(Native.QueryInterface(multiFields[col], VtableLane.IidField, out multiFieldsTyped[col]), $"QueryInterface Field[{col}]");
                        }
                    }
                    t1 = Native.Qpc();
                    acquire = new Interval(t0, t1);
                    fieldType = (int)InvokeScalar(multiFields[0], "Type");
                    fieldSize = c.ColumnCount;

                    if (c.PrePassDelayMs > 0)
                    {
                        Thread.Sleep(c.PrePassDelayMs);
                    }

                    for (int p = 0; p < c.Passes; p++)
                    {
                        if (p > 0)
                        {
                            InvokeVoid(rs, "MoveFirst");
                        }
                        CounterSnapshot before = CounterSnapshot.Read(implementation);
                        PassResult result;
                        long start, end;
                        if (c.Surface == "native-vtable/x64")
                        {
                            var lane = new VtableLane(rsTyped);
                            start = Native.Qpc();
                            result = Bodies.RunRowLoopAllCols(ref lane, c, multiFieldsTyped);
                            end = Native.Qpc();
                        }
                        else
                        {
                            var lane = new DispatchLane(rs);
                            start = Native.Qpc();
                            result = Bodies.RunRowLoopAllCols(ref lane, c, multiFields);
                            end = Native.Qpc();
                        }
                        CounterSnapshot after = CounterSnapshot.Read(implementation);
                        passes.Add(new Pass(p, new Interval(start, end), result.Rows, result.Sink, result.TextUnits, result.Entries, result.Releases, CounterSnapshot.Vector(before, after)));
                    }
                    shape = new Shape(passes.Count > 0 ? passes[0].Rows : 0, fieldType, fieldSize, actualFileLength, actualFileLength / 4096, c.RecordsetType);

                    t0 = Native.Qpc();
                    for (int col = 0; col < multiFieldsTyped.Length; col++) Release(ref multiFieldsTyped[col]);
                    for (int col = 0; col < multiFields.Length; col++) Release(ref multiFields[col]);
                    Release(ref fields);
                    Release(ref rsTyped);
                    InvokeVoid(rs, "Close");
                    Release(ref rs);
                    InvokeVoid(db, "Close");
                    Release(ref db);
                    t1 = Native.Qpc();
                    close = new Interval(t0, t1);
                }
                else
                {
                    t0 = Native.Qpc();
                    fields = InvokePropertyObject(rs, "Fields");
                    field = InvokeObject(fields, "Item", [Bstr(c.Field)], Native.DispatchMethod | Native.DispatchPropertyGet);
                    t1 = Native.Qpc();
                    acquire = new Interval(t0, t1);
                    if (c.Index is { } indexName)
                    {
                        SetIndex(rs, indexName);
                    }
                    fieldType = (int)InvokeScalar(field, "Type");
                    fieldSize = (int)InvokeScalar(field, "Size");
                    nint typedField = field, typedFields = fields;
                    if (c.Surface == "native-vtable/x64")
                    {
                        Check(Native.QueryInterface(rs, VtableLane.IidRecordset, out rsTyped), "QueryInterface Recordset");
                        Check(Native.QueryInterface(field, VtableLane.IidField, out typedField), "QueryInterface Field");
                        Check(Native.QueryInterface(fields, VtableLane.IidFields, out typedFields), "QueryInterface Fields");
                    }
                    if (c.PrePassDelayMs > 0)
                    {
                        Thread.Sleep(c.PrePassDelayMs);
                    }
                    // VBA passes a string literal as a BSTR and a numeric literal 0 as VT_I2; one index for the whole run.
                    Variant index = c.Body == "named" ? Bstr(c.Field) : new Variant { Vt = Native.VtI2, Int64 = c.FieldOrdinal };
                    try
                    {
                        for (int p = 0; p < c.Passes; p++)
                        {
                            if (p > 0)
                            {
                                InvokeVoid(rs, "MoveFirst");
                            }
                            CounterSnapshot before = CounterSnapshot.Read(implementation);
                            PassResult result;
                            long start, end;
                            if (c.Surface == "native-vtable/x64")
                            {
                                var lane = new VtableLane(rsTyped);
                                start = Native.Qpc();
                                result = Bodies.Run(ref lane, c, typedField, typedFields, &index);
                                end = Native.Qpc();
                            }
                            else
                            {
                                var lane = new DispatchLane(rs);
                                start = Native.Qpc();
                                result = Bodies.Run(ref lane, c, field, fields, &index);
                                end = Native.Qpc();
                            }
                            CounterSnapshot after = CounterSnapshot.Read(implementation);
                            passes.Add(new Pass(p, new Interval(start, end), result.Rows, result.Sink, result.TextUnits, result.Entries, result.Releases, CounterSnapshot.Vector(before, after)));
                        }
                    }
                    finally
                    {
                        if (index.Vt == Native.VtBstr)
                        {
                            Native.SysFreeString(index.Pointer);
                        }
                        if (typedField != field)
                        {
                            _ = Native.Release(typedField);
                        }
                        if (typedFields != fields)
                        {
                            _ = Native.Release(typedFields);
                        }
                    }
                    shape = new Shape(passes.Count > 0 ? passes[0].Rows : 0, fieldType, fieldSize, actualFileLength, actualFileLength / 4096, c.RecordsetType);

                    t0 = Native.Qpc();
                    Release(ref field);
                    Release(ref fields);
                    Release(ref rsTyped);
                    InvokeVoid(rs, "Close");
                    Release(ref rs);
                    InvokeVoid(db, "Close");
                    Release(ref db);
                    t1 = Native.Qpc();
                    close = new Interval(t0, t1);
                }
            }
        }
        catch (Exception e) when (e is MeasuredCallException or InvalidOperationException or InvalidDataException or IOException)
        {
            outcome = "failed";
            failure = e.Message;
        }
        finally
        {
            if (sqlBstr != 0)
            {
                Native.SysFreeString(sqlBstr);
                sqlBstr = 0;
            }
            for (int col = 0; col < multiFieldsTyped.Length; col++) Release(ref multiFieldsTyped[col]);
            for (int col = 0; col < multiFields.Length; col++) Release(ref multiFields[col]);
            Release(ref adoRs);
            Release(ref adoConn);
            Release(ref qdfTyped);
            Release(ref qdf);
            Release(ref qdfs);
            Release(ref field);
            Release(ref fields);
            Release(ref rsTyped);
            Release(ref rs);
            Release(ref dbTyped);
            Release(ref db);
            Release(ref engine);
            candidate?.Dispose();
            if (coHr >= 0)
            {
                Native.CoUninitialize();
            }
        }
        var sample = new Sample(Sample.CurrentSchema, o.Require("run-id"), c.Name, int.Parse(o.Require("block"), System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(o.Require("position"), System.Globalization.CultureInfo.InvariantCulture), variant, outcome, frequency, processStart, passes)
        {
            Failure = failure, Copy = copy, Open = open, Acquire = acquire, Close = close, Shape = shape, Configuration = config,
        };
        EvidenceJson.WriteAtomic(outPath, sample);
        if (workDir is not null)
        {
            try
            {
                Directory.Delete(workDir, recursive: true);
            }
            catch (IOException)
            {
                // A lock file still held is left for the next run's directory; the sample is already written.
            }
        }
        return outcome == "completed" ? 0 : 1;
    }

    public static PerformanceCase ReadCase(string path)
    {
        PerformanceCase c = EvidenceJson.Read<PerformanceCase>(path);
        c.Validate();
        return c;
    }

    private static FixtureCopy CopyFixture(string repo, CaseFixture fixture, string workDir, out long actualFileLength)
    {
        string source;
        string expectedSha;
        if (fixture.Recipe is { } recipe)
        {
            SyntheticFixtures.ResolvedFixture resolved = SyntheticFixtures.EnsureFixture(recipe);
            source = resolved.Path;
            expectedSha = resolved.Sha256;
        }
        else
        {
            // The raw copy in the store's cache is decompressed before the timed copy (ArtifactStore).
            source = ArtifactStore.ForRepository(repo).Locate(fixture.Sha256) ?? throw new FileNotFoundException($"fixture {fixture.Sha256} is not in evidence/artifacts");
            expectedSha = fixture.Sha256;
        }
        string destination = Path.Combine(workDir, fixture.FileName);
        long t0 = Native.Qpc();
        File.Copy(source, destination, overwrite: false);
        long t1 = Native.Qpc();
        string sha = Hashing.Sha256File(destination);
        if (!string.Equals(sha, expectedSha, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"fixture copy {destination} is {sha}, the case/manifest names {expectedSha}");
        }
        actualFileLength = new FileInfo(destination).Length;
        return new FixtureCopy(source, destination, sha, new Interval(t0, t1));
    }

    private static void VerifyAdoProvenance(string implementation, string progId, string modulePath)
    {
        if (implementation == "calcdb")
        {
            if (!modulePath.EndsWith("CalcDb.dll", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Provenance failure: expected CalcDb.dll for {progId} under calcdb, got '{modulePath}'.");
            }
        }
        else if (!modulePath.EndsWith("msado15.dll", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Provenance failure: expected msado15.dll for {progId} under ace, got '{modulePath}'.");
        }
    }

    private static RunConfiguration Configuration(string implementation, string engineModule, string desktop)
    {
        string client = Environment.ProcessPath ?? "(unknown)";
        string source = typeof(SampleRun).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "CalcDbSource")?.Value ?? "(unknown)";
        return new RunConfiguration(
            implementation,
            Identity(engineModule),
            Identity(client),
            source,
            RuntimeInformation.FrameworkDescription,
            RuntimeInformation.OSDescription,
            RuntimeInformation.ProcessArchitecture.ToString(),
            Environment.ProcessorCount,
            Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "(unknown)",
            $"server {GCSettings.IsServerGC}, latency {GCSettings.LatencyMode}",
            "client: .NET JIT with tiered compilation as configured: " + (AppContext.GetData("System.Runtime.TieredCompilation") ?? "default") + ", PGO " + (AppContext.GetData("System.Runtime.TieredPGO") ?? "default") + "; CalcDb.dll: NativeAOT",
            implementation == "calcdb" ? "CalcDb cost counters always on (plain thread-local increments, no formatting); read outside timed intervals" : "no engine counters; client counts only",
            "new process; fixture copied to a new path (not a cold-cache claim); engine session new at open; OS cache state not controlled",
            desktop);
    }

    private static ModuleIdentity Identity(string path) =>
        File.Exists(path) ? new ModuleIdentity(path, Hashing.Sha256File(path)) { FileVersion = FileVersionInfo.GetVersionInfo(path).FileVersion } : new ModuleIdentity(path, "(missing)");

    private static void Check(int hr, string what)
    {
        if (hr < 0)
        {
            throw new MeasuredCallException(what, hr);
        }
    }

    private static void Release(ref nint p)
    {
        if (p != 0)
        {
            _ = Native.Release(p);
            p = 0;
        }
    }

    /// <summary>Recordset.Index = name through the Recordset vtable (put at byte 136), once at setup.</summary>
    private static void SetIndex(nint rs, string name)
    {
        Check(Native.QueryInterface(rs, VtableLane.IidRecordset, out nint typed), "QueryInterface Recordset");
        nint bstr = Native.SysAllocString(name);
        try
        {
            Check(((delegate* unmanaged<nint, nint, int>)(*(nint**)typed)[136 / 8])(typed, bstr), "Index = " + name);
        }
        finally
        {
            Native.SysFreeString(bstr);
            _ = Native.Release(typed);
        }
    }

    private static Variant Bstr(string text) => new() { Vt = Native.VtBstr, Pointer = Native.SysAllocString(text) };

    private static Variant Bool(bool value) => new() { Vt = Native.VtBool, Int64 = value ? -1 : 0 };

    private static Variant I4(int value) => new() { Vt = Native.VtI4, Int64 = value };

    private static int Id(nint target, string member)
    {
        Check(Native.GetId(target, member, out int id), "GetIDsOfNames " + member);
        return id;
    }

    /// <summary>Invoke a method that returns an object; BSTR arguments are unconditionally freed even when GetIDsOfNames or Invoke throws (BUG-CRB-022).</summary>
    internal static nint InvokeObject(nint target, string member, Variant[] args, ushort flags = Native.DispatchMethod) =>
        InvokeObjectCore(target, member, args, flags, Id, InvokeNative, Native.SysFreeString);

    private static nint InvokePropertyObject(nint target, string member)
    {
        Variant r = default;
        Check(Native.Invoke(target, Id(target, member), Native.DispatchPropertyGet, [], &r), member);
        return r.Pointer;
    }

    private static long InvokeScalar(nint target, string member)
    {
        Variant r = default;
        Check(Native.Invoke(target, Id(target, member), Native.DispatchPropertyGet, [], &r), member);
        Variant i4 = default;
        Check(Native.VariantChangeType(&i4, &r, 0, Native.VtI4), member + " as Long");
        _ = Native.VariantClear(&r);
        return (int)i4.Int64;
    }

    private static void InvokeVoid(nint target, string member)
    {
        Variant r = default;
        Check(Native.Invoke(target, Id(target, member), Native.DispatchMethod, [], &r), member);
        _ = Native.VariantClear(&r);
    }

    private static void InvokeVoidArgs(nint target, string member, Variant[] args)
    {
        Variant r = default;
        int hr;
        try
        {
            hr = Native.Invoke(target, Id(target, member), Native.DispatchMethod, args, &r);
        }
        finally
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Vt == Native.VtBstr && args[i].Pointer != 0)
                {
                    Native.SysFreeString(args[i].Pointer);
                    args[i].Pointer = 0;
                }
            }
            _ = Native.VariantClear(&r);
        }
        Check(hr, member);
    }

    internal static nint InvokeObjectCore(
        nint target,
        string member,
        Variant[] args,
        ushort flags,
        Func<nint, string, int> resolveId,
        DispatchInvoke invoke,
        Action<nint> freeBstr)
    {
        Variant r = default;
        int hr;
        try
        {
            hr = invoke(target, resolveId(target, member), flags, args, out r);
        }
        finally
        {
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i].Vt == Native.VtBstr && args[i].Pointer != 0)
                {
                    freeBstr(args[i].Pointer);
                    args[i].Pointer = 0;
                }
            }
        }
        Check(hr, member);
        return r.Pointer;
    }

    internal delegate int DispatchInvoke(nint target, int id, ushort flags, Variant[] args, out Variant result);

    private static int InvokeNative(nint target, int id, ushort flags, Variant[] args, out Variant result)
    {
        result = default;
        fixed (Variant* pResult = &result)
        {
            return Native.Invoke(target, id, flags, args, pResult);
        }
    }
}

/// <summary>
/// CalcDb's cost counters read through its <c>CalcDbCostCounters</c> export (calcdb.cost-counters/1). ACE has no such
/// counters: its vector names them unavailable (T-EVID-41), never zero.
/// </summary>
internal sealed unsafe class CounterSnapshot
{
    public const string AceUnavailable = "engine work (calls, allocations, decodes, page I/O): ACE exposes no counters and native attribution is not available (T-EVID-41)";

    private CounterSnapshot(string? schema, List<(string Name, string Unit, string Exactness, string Scope, long Value)> values)
    {
        Schema = schema;
        Values = values;
    }

    public string? Schema { get; }

    public List<(string Name, string Unit, string Exactness, string Scope, long Value)> Values { get; }

    public static CounterSnapshot Read(string implementation)
    {
        if (implementation != "calcdb")
        {
            return new CounterSnapshot(null, []);
        }
        nint module = Native.GetModuleHandleW("CalcDb.dll");
        nint export = module == 0 ? 0 : Native.GetProcAddress(module, "CalcDbCostCounters");
        if (export == 0)
        {
            throw new InvalidOperationException("CalcDb.dll is not loaded or has no CalcDbCostCounters export");
        }
        var read = (delegate* unmanaged<byte*, int, int*, int>)export;
        int needed = 0;
        _ = read(null, 0, &needed);
        byte[] buffer = new byte[needed];
        int hr;
        fixed (byte* b = buffer)
        {
            hr = read(b, buffer.Length, &needed);
        }
        if (hr < 0)
        {
            throw new InvalidOperationException("CalcDbCostCounters failed: " + Native.Hr(hr));
        }
        using JsonDocument doc = JsonDocument.Parse(buffer);
        var values = new List<(string, string, string, string, long)>();
        foreach (JsonElement e in doc.RootElement.GetProperty("counters").EnumerateArray())
        {
            values.Add((e.GetProperty("name").GetString()!, e.GetProperty("unit").GetString()!, e.GetProperty("exactness").GetString()!, e.GetProperty("scope").GetString()!, e.GetProperty("value").GetInt64()));
        }
        return new CounterSnapshot(doc.RootElement.GetProperty("schema").GetString(), values);
    }

    public static CostVector Vector(CounterSnapshot before, CounterSnapshot after)
    {
        if (before.Schema is null)
        {
            return new CostVector(CostVector.NoCounters, [], [AceUnavailable]);
        }
        var readings = new List<CounterReading>();
        for (int i = 0; i < before.Values.Count && i < after.Values.Count; i++)
        {
            (string name, string unit, string exactness, string scope, long start) = before.Values[i];
            readings.Add(new CounterReading(name, unit, exactness, scope, start, after.Values[i].Value));
        }
        // CalcDb subtracts the counter export's own managed allocations; the client process's allocations are not here.
        return new CostVector(before.Schema, readings, ["native allocator capacity and frees by the client (R-STRING-1: external-free visibility)", "CPU branches and cache misses (no hardware profile in this lane)"]);
    }
}
