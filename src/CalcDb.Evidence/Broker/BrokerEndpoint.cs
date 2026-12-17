using System.IO.Pipes;

namespace CalcDb.Evidence;

/// <summary>
/// The broker's endpoint: a named pipe (<c>\\.\pipe\calcdb-oracle</c> on Windows) carrying <c>calcdb-oracle/1</c> frames,
/// open to the current user only (oracle-service.md, Topology: "lane on Windows -- named pipe --> broker"). One thread per
/// connection reads frames; answers are written by the broker's threads through the connection's sink.
/// <list type="bullet">
/// <item>hello → hello (protocol, broker process id); submit → env, wait, answer frames and done, or error;</item>
/// <item>put → put (<see cref="PutAck"/>); get → get (<see cref="GetChunk"/>) or error <c>not-found</c>;</item>
/// <item>ping → pong; status → status (<see cref="BrokerStatus"/>); shutdown → done, then the broker stops; done ends the connection.</item>
/// </list>
/// </summary>
public sealed class BrokerEndpoint : IDisposable
{
    private readonly OracleBroker _broker;
    private readonly string _pipe;
    private readonly CancellationTokenSource _stop = new();
    private readonly ManualResetEventSlim _shutdown = new();
    private Thread? _accept;

    public BrokerEndpoint(OracleBroker broker, string pipe)
    {
        _broker = broker;
        _pipe = pipe;
    }

    /// <summary>Set when a client asked the broker to shut down.</summary>
    public WaitHandle ShutdownRequested => _shutdown.WaitHandle;

    /// <summary>Listen. On Windows the first instance is exclusive, so a second broker on the same name fails here.</summary>
    /// <exception cref="IOException">Another broker already listens on the name.</exception>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        NamedPipeServerStream first;
        try
        {
            first = Create(first: true);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException($"a broker already listens on pipe '{_pipe}'", ex);
        }
        // The accept loop lives for the endpoint's lifetime; keep it off the shared thread pool (task x4mw).
        _accept = new Thread(() => AcceptLoop(first)) { IsBackground = true, Name = "broker accept" };
        _accept.Start();
    }

    /// <summary>Raise <see cref="ShutdownRequested"/> as a shutdown frame would (Ctrl+C at the broker's console).</summary>
    public void RequestShutdown()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }
        try
        {
            _shutdown.Set();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private NamedPipeServerStream Create(bool first)
    {
        PipeOptions options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        if (first && OperatingSystem.IsWindows())
        {
            options |= PipeOptions.FirstPipeInstance;
        }
        return new NamedPipeServerStream(_pipe, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, options);
    }

    private void AcceptLoop(NamedPipeServerStream server)
    {
        while (true)
        {
            try
            {
                server.WaitForConnectionAsync(_stop.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                server.Dispose();
                return;
            }
            catch (IOException)
            {
                // A client that connected and vanished at once: listen again unless stopping.
                server.Dispose();
                if (Volatile.Read(ref _disposed) || _stop.IsCancellationRequested)
                {
                    return;
                }
                server = Create(first: false);
                continue;
            }
            NamedPipeServerStream connected = server;
            var sink = new ConnectionSink(connected);
            bool accepted = false;
            lock (_connectionsLock)
            {
                if (!_disposed)
                {
                    var thread = new Thread(() => Serve(connected, sink)) { IsBackground = true, Name = "broker connection" };
                    _connections[sink] = thread;
                    // Start while holding _connectionsLock so Dispose never sees an unstarted thread.
                    thread.Start();
                    accepted = true;
                }
            }
            if (!accepted)
            {
                sink.Close();
                return;
            }
            if (Volatile.Read(ref _disposed) || _stop.IsCancellationRequested)
            {
                return;
            }
            server = Create(first: false);
        }
    }

    private void Serve(NamedPipeServerStream stream, ConnectionSink sink)
    {
        try
        {
            while (!Volatile.Read(ref _disposed))
            {
                Frame? read = OracleFrames.Read(stream);
                if (read is not { } frame || frame.Type == FrameType.Done || Volatile.Read(ref _disposed))
                {
                    return;
                }
                try
                {
                    switch (frame.Type)
                    {
                        case FrameType.Hello:
                            sink.Send(FrameType.Hello, new HelloBody(OracleFrames.Protocol, "calcdb-oracle broker") { ProcessId = Environment.ProcessId });
                            break;
                        case FrameType.Submit:
                            ClientSubmitBody submit = frame.Parse<ClientSubmitBody>();
                            if (Volatile.Read(ref _disposed))
                            {
                                return;
                            }
                            if (_broker.Submit(submit, sink.ForSubmit()) is { } error)
                            {
                                sink.Send(FrameType.Error, error);
                            }
                            break;
                        case FrameType.Put:
                            PutBody put = frame.Parse<PutBody>();
                            if (Volatile.Read(ref _disposed))
                            {
                                return;
                            }
                            sink.Send(FrameType.Put, _broker.Put(put));
                            break;
                        case FrameType.Get:
                            GetBody get = frame.Parse<GetBody>();
                            if (Volatile.Read(ref _disposed))
                            {
                                return;
                            }
                            if (_broker.Get(get) is { } chunk)
                            {
                                sink.Send(FrameType.Get, chunk);
                            }
                            else
                            {
                                sink.Send(FrameType.Error, new ErrorBody("not-found", $"no content {get.Sha256}"));
                            }
                            break;
                        case FrameType.Ping:
                            sink.Send(FrameType.Pong, frame.Parse<SeqBody>());
                            break;
                        case FrameType.Status:
                            if (Volatile.Read(ref _disposed))
                            {
                                return;
                            }
                            sink.Send(FrameType.Status, _broker.Status());
                            break;
                        case FrameType.Shutdown:
                            RequestShutdown();
                            sink.Send(FrameType.Done, new DoneBody("shutdown", 0, 0));
                            break;
                        default:
                            sink.Send(FrameType.Error, new ErrorBody("protocol", $"unexpected {frame.Type} frame"));
                            return;
                    }
                }
                catch (JobConflictException ex)
                {
                    if (!Volatile.Read(ref _disposed))
                    {
                        sink.Send(FrameType.Error, new ErrorBody("conflict", ex.Message));
                    }
                }
                catch (Exception ex) when (ex is OracleProtocolException or FormatException or EvidenceFormatException)
                {
                    if (!Volatile.Read(ref _disposed))
                    {
                        sink.Send(FrameType.Error, new ErrorBody("malformed", ex.Message));
                    }
                }
            }
        }
        catch (OracleProtocolException ex)
        {
            if (!Volatile.Read(ref _disposed))
            {
                sink.Send(FrameType.Error, new ErrorBody("malformed", ex.Message));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The client went away or the endpoint is shutting down; answers for it are kept and a resend gets them.
        }
        finally
        {
            sink.Close();
            lock (_connectionsLock)
            {
                _connections.Remove(sink);
            }
        }
    }

    public void Dispose()
    {
        List<(ConnectionSink Sink, Thread Thread)> active;
        lock (_connectionsLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            active = [.. _connections.Select(kv => (kv.Key, kv.Value))];
        }
        _stop.Cancel();
        _accept?.Join(TimeSpan.FromSeconds(5));
        foreach ((ConnectionSink sink, _) in active)
        {
            sink.Close();
        }
        Thread current = Thread.CurrentThread;
        foreach ((_, Thread thread) in active)
        {
            if (!ReferenceEquals(thread, current))
            {
                thread.Join(TimeSpan.FromSeconds(5));
            }
        }
        _stop.Dispose();
        _shutdown.Dispose();
    }

    /// <summary>One connection's writer: frames from several threads, one at a time; environment entries once each.</summary>
    private sealed class ConnectionSink(Stream stream) : IAnswerSink
    {
        private const int MaxErrorMessageLength = 4096;

        private readonly Lock _lock = new();
        private readonly HashSet<string> _envs = new(StringComparer.Ordinal);
        private volatile bool _closed;
        private int _streamDisposed;
        private bool _directAborted;

        public IAnswerSink ForSubmit() => new SubmitSink(this);

        public void Send<T>(FrameType type, T body)
        {
            lock (_lock)
            {
                if (_closed)
                {
                    return;
                }
                Frame frame = Frame.Of(type, body);
                if (!FitsFrame(frame, out string? oversize))
                {
                    WriteFrameCore(Frame.Of(FrameType.Error, new ErrorBody("protocol", Truncate(oversize!))));
                    return;
                }
                WriteFrameCore(frame);
            }
        }

        public void Answer(BrokerAnswer answer, EnvironmentEntry? environment) =>
            WriteSubmitAnswer(answer, environment, ref _directAborted);

        public void Wait(WaitBody wait) =>
            WriteSubmitWait(wait, ref _directAborted);

        public void Done(DoneBody done) =>
            WriteSubmitDone(done, ref _directAborted);

        private void WriteSubmitAnswer(BrokerAnswer answer, EnvironmentEntry? environment, ref bool aborted)
        {
            lock (_lock)
            {
                if (_closed || aborted)
                {
                    return;
                }

                Frame? envFrame = null;
                string? pendingEnvId = null;
                if (environment is not null && answer.EnvId is { } envId && !_envs.Contains(envId))
                {
                    Frame candidateEnv = Frame.Of(FrameType.Env, new EnvBody(envId, environment));
                    if (!FitsFrame(candidateEnv, out string? envOversize))
                    {
                        // Never mark envId sent, never emit an Answer referencing an unsent EnvId, and abort this
                        // submit's remaining frames so Submit -> ... -> Done(Count) framing stays synchronized.
                        aborted = true;
                        WriteFrameCore(Frame.Of(FrameType.Error, new ErrorBody("protocol", Truncate(envOversize!))
                        {
                            Id = answer.Id,
                            Seq = answer.Seq,
                        }));
                        return;
                    }
                    envFrame = candidateEnv;
                    pendingEnvId = envId;
                }

                Frame answerFrame = Frame.Of(FrameType.Answer, answer);
                if (!FitsFrame(answerFrame, out string? answerOversize))
                {
                    aborted = true;
                    WriteFrameCore(Frame.Of(FrameType.Error, new ErrorBody("protocol", Truncate(answerOversize!))
                    {
                        Id = answer.Id,
                        Seq = answer.Seq,
                    }));
                    return;
                }

                if (envFrame is { } ef)
                {
                    if (!WriteFrameCore(ef))
                    {
                        return;
                    }
                    // Record envId only after FrameType.Env succeeded on the wire.
                    _envs.Add(pendingEnvId!);
                }

                WriteFrameCore(answerFrame);
            }
        }

        private void WriteSubmitWait(WaitBody wait, ref bool aborted)
        {
            lock (_lock)
            {
                if (_closed || aborted)
                {
                    return;
                }
                Frame frame = Frame.Of(FrameType.Wait, wait);
                if (!FitsFrame(frame, out string? oversize))
                {
                    aborted = true;
                    WriteFrameCore(Frame.Of(FrameType.Error, new ErrorBody("protocol", Truncate(oversize!))
                    {
                        Id = wait.Id,
                        Seq = wait.Seq,
                    }));
                    return;
                }
                WriteFrameCore(frame);
            }
        }

        private void WriteSubmitDone(DoneBody done, ref bool aborted)
        {
            lock (_lock)
            {
                if (_closed || aborted)
                {
                    return;
                }
                Frame frame = Frame.Of(FrameType.Done, done);
                if (!FitsFrame(frame, out string? oversize))
                {
                    aborted = true;
                    WriteFrameCore(Frame.Of(FrameType.Error, new ErrorBody("protocol", Truncate(oversize!))
                    {
                        Id = done.Id,
                        Seq = done.Seq,
                    }));
                    return;
                }
                WriteFrameCore(frame);
            }
        }

        private static bool FitsFrame(Frame frame, out string? error)
        {
            int length = frame.Body.Length + 1;
            if (length > OracleFrames.MaxFrame)
            {
                error = $"A {frame.Type} frame of {length} bytes exceeds {OracleFrames.MaxFrame}.";
                return false;
            }
            error = null;
            return true;
        }

        private static string Truncate(string message) =>
            message.Length <= MaxErrorMessageLength ? message : message[..MaxErrorMessageLength] + "...";

        private bool WriteFrameCore(Frame frame)
        {
            if (_closed)
            {
                return false;
            }
            try
            {
                OracleFrames.Write(stream, frame);
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _closed = true;
                return false;
            }
        }

        public void Close()
        {
            _closed = true;
            if (Interlocked.Exchange(ref _streamDisposed, 1) == 0)
            {
                stream.Dispose();
            }
        }

        private sealed class SubmitSink(ConnectionSink owner) : IAnswerSink
        {
            private bool _aborted;

            public void Answer(BrokerAnswer answer, EnvironmentEntry? environment) =>
                owner.WriteSubmitAnswer(answer, environment, ref _aborted);

            public void Wait(WaitBody wait) =>
                owner.WriteSubmitWait(wait, ref _aborted);

            public void Done(DoneBody done) =>
                owner.WriteSubmitDone(done, ref _aborted);
        }
    }

    private readonly Lock _connectionsLock = new();

    private readonly Dictionary<ConnectionSink, Thread> _connections = [];

    private bool _disposed;
}
