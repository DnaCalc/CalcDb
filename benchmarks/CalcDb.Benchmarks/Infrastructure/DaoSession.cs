using Pia = Microsoft.Office.Interop.Access.Dao;

namespace CalcDb.Benchmarks.Infrastructure;

/// <summary>
/// Owns one STA DAO engine/workspace/database session and its isolated working copy of an immutable fixture.
/// </summary>
public sealed class DaoSession : IDisposable
{
    private readonly int _ownerThreadId;
    private Pia._DBEngine? _engine;
    private Pia.Workspaces? _workspaces;
    private Pia.Workspace? _workspace;
    private Pia.Database? _database;
    private string? _workDir;
    private string? _workDbPath;
    private bool _disposed;

    public EngineKind EngineKind { get; }
    public string EngineModule { get; }
    public Pia._DBEngine Engine => _engine ?? throw new ObjectDisposedException(nameof(DaoSession));
    public Pia.Workspace Workspace => _workspace ?? throw new InvalidOperationException("No workspace open.");
    public Pia.Database Database => _database ?? throw new InvalidOperationException("No database open.");
    public string DatabasePath => _workDbPath ?? throw new InvalidOperationException("No database open.");

    public DaoSession(EngineKind engineKind)
    {
        DaoEngineFactory.EnsureSta();
        _ownerThreadId = Environment.CurrentManagedThreadId;
        EngineKind = engineKind;
        _engine = DaoEngineFactory.Create(engineKind, out string moduleName);
        EngineModule = moduleName;
        _workspaces = _engine.Workspaces;
        _workspace = _workspaces[0];
    }

    public void AssertOwnerThread()
    {
        if (Environment.CurrentManagedThreadId != _ownerThreadId)
        {
            throw new InvalidOperationException($"DaoSession accessed from thread {Environment.CurrentManagedThreadId}, expected STA thread {_ownerThreadId}.");
        }
    }

    public void OpenFixtureCopy(string fixturePath, bool readOnly, bool exclusive = false)
    {
        AssertOwnerThread();
        CloseDatabaseAndDeleteCopy();

        string dir = Path.Combine(
            Path.GetTempPath(),
            "CalcDb.Benchmarks",
            $"p{Environment.ProcessId}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string dest = Path.Combine(dir, "work.accdb");
        File.Copy(fixturePath, dest, overwrite: true);

        _workDir = dir;
        _workDbPath = dest;
        _database = Workspace.OpenDatabase(dest, exclusive, readOnly);
    }

    public void CloseDatabaseAndDeleteCopy(bool deleteDirectory = true)
    {
        AssertOwnerThread();
        DaoRelease.CloseAndReleaseDatabase(ref _database);

        string? dir = _workDir;
        _workDir = null;
        _workDbPath = null;
        if (deleteDirectory && dir is not null && Directory.Exists(dir))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup of temp working copy.
            }
            catch (UnauthorizedAccessException)
            {
                // Best-effort cleanup if ACE delayed lock-file release.
            }
        }
    }

    public void SafeRollbackIfNeeded()
    {
        if (_workspace is null)
        {
            return;
        }
        try
        {
            _workspace.Rollback();
        }
        catch
        {
            // No active transaction.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        CloseDatabaseAndDeleteCopy();
        DaoRelease.ReleaseOnce(ref _workspace);
        DaoRelease.ReleaseOnce(ref _workspaces);
        DaoRelease.ReleaseOnce(ref _engine);
    }
}
