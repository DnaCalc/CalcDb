using System.Diagnostics;

namespace CalcDb.Perf.Tests;

/// <summary>
/// Wave 128 Track 2 regression tests for <c>BUG-CRB-022</c> items 2–3 (<c>II-15 §§25–30</c>, <c>W-01/dao-cost</c>):
/// <list type="bullet">
///   <item><see cref="Program.ReadProcessOutputToEnd"/> drains redirected stderr concurrently with stdout so &gt;4 KB
///     of stderr written before stdout never deadlocks the child pipe.</item>
///   <item><see cref="SampleRun.InvokeObjectCore"/> unconditionally frees every <c>VT_BSTR</c> argument in a
///     <c>finally</c> block even when <c>GetIDsOfNames</c> (<c>Id</c>) or <c>Invoke</c> throws.</item>
/// </list>
/// </summary>
public sealed class Wave128PerfProcessAndBstrSafetyTests
{
    [Fact]
    public async Task ReadProcessOutputToEnd_drains_large_stderr_before_stdout_without_deadlocking()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "calcdb-perf-w128-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // Write 32 KB of stderr before 16 KB of stdout: synchronous StandardOutput.ReadToEnd() followed by
            // StandardError.ReadToEnd() would deadlock on the 4 KB Windows pipe buffer.
            string errFile = Path.Combine(tempDir, "err.txt");
            string outFile = Path.Combine(tempDir, "out.txt");
            string errPayload = new('E', 32 * 1024);
            string outPayload = new('O', 16 * 1024);
            File.WriteAllText(errFile, errPayload);
            File.WriteAllText(outFile, outPayload);

            var psi = new ProcessStartInfo("cmd.exe", "/c type err.txt 1>&2 & type out.txt")
            {
                WorkingDirectory = tempDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            using Process proc = Process.Start(psi) ?? throw new IOException("could not start cmd.exe");
            string combined = await Task.Run(() => Program.ReadProcessOutputToEnd(proc)).WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal(0, proc.ExitCode);
            Assert.Contains(outPayload, combined, StringComparison.Ordinal);
            Assert.Contains(errPayload, combined, StringComparison.Ordinal);
        }
        finally
        {
            try
            {
                Directory.Delete(tempDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void InvokeObjectCore_unconditionally_frees_all_BSTR_args_when_resolveId_or_invoke_throws_or_succeeds()
    {
        // 1. GetIDsOfNames (resolveId) throws MeasuredCallException -> every VT_BSTR in args must still be freed.
        var freedOnIdThrow = new List<nint>();
        nint b1 = Native.SysAllocString("first-bstr");
        nint b2 = Native.SysAllocString("second-bstr");
        Variant[] args1 =
        [
            new Variant { Vt = Native.VtBstr, Pointer = b1 },
            new Variant { Vt = Native.VtI4, Int64 = 42 },
            new Variant { Vt = Native.VtBstr, Pointer = b2 },
        ];
        bool invokeCalled = false;
        Assert.Throws<MeasuredCallException>(() => SampleRun.InvokeObjectCore(
            target: 0x1000,
            member: "MissingMember",
            args: args1,
            flags: Native.DispatchMethod,
            resolveId: (_, m) => throw new MeasuredCallException("GetIDsOfNames " + m, unchecked((int)0x80020006)),
            invoke: (nint _, int _, ushort _, Variant[] _, out Variant result) =>
            {
                result = default;
                invokeCalled = true;
                return 0;
            },
            freeBstr: ptr =>
            {
                freedOnIdThrow.Add(ptr);
                Native.SysFreeString(ptr);
            }));

        Assert.False(invokeCalled);
        Assert.Equal([b1, b2], freedOnIdThrow);
        Assert.Equal(0, args1[0].Pointer);
        Assert.Equal(42, args1[1].Int64);
        Assert.Equal(0, args1[2].Pointer);

        // 2. Invoke returns failing HRESULT -> VT_BSTR args are freed and MeasuredCallException is thrown.
        var freedOnFailHr = new List<nint>();
        nint b3 = Native.SysAllocString("fail-hr-bstr");
        Variant[] args2 = [new Variant { Vt = Native.VtBstr, Pointer = b3 }];
        Assert.Throws<MeasuredCallException>(() => SampleRun.InvokeObjectCore(
            target: 0x1000,
            member: "OpenDatabase",
            args: args2,
            flags: Native.DispatchMethod,
            resolveId: (_, _) => 7,
            invoke: (nint _, int _, ushort _, Variant[] _, out Variant result) =>
            {
                result = default;
                return unchecked((int)0x80020009);
            },
            freeBstr: ptr =>
            {
                freedOnFailHr.Add(ptr);
                Native.SysFreeString(ptr);
            }));
        Assert.Equal([b3], freedOnFailHr);
        Assert.Equal(0, args2[0].Pointer);

        // 3. Successful invoke -> VT_BSTR args are freed and returned object pointer is preserved.
        var freedOnSuccess = new List<nint>();
        nint b4 = Native.SysAllocString("ok-bstr");
        Variant[] args3 = [new Variant { Vt = Native.VtBstr, Pointer = b4 }];
        nint result = SampleRun.InvokeObjectCore(
            target: 0x1000,
            member: "OpenDatabase",
            args: args3,
            flags: Native.DispatchMethod,
            resolveId: (_, _) => 7,
            invoke: (nint _, int _, ushort _, Variant[] _, out Variant outResult) =>
            {
                outResult = new Variant { Vt = 9, Pointer = 0x5555 };
                return 0;
            },
            freeBstr: ptr =>
            {
                freedOnSuccess.Add(ptr);
                Native.SysFreeString(ptr);
            });
        Assert.Equal(0x5555, result);
        Assert.Equal([b4], freedOnSuccess);
        Assert.Equal(0, args3[0].Pointer);
    }
}
