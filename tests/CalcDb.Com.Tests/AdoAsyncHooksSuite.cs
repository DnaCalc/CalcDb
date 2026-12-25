namespace CalcDb.Com.Tests;

/// <summary>
/// Serialized non-parallel xUnit collection for ADO asynchronous test suites using
/// <see cref="CalcDb.Com.Ado.AdoAsyncTestHooks"/> or exercising <c>adAsyncConnect</c>/<c>adAsyncExecute</c>/
/// <c>adAsyncFetch</c>/<c>adAsyncFetchNonBlocking</c> ThreadPool completion timing.
/// Prevents cross-collection ThreadPool contention and async-hook interference.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AdoAsyncHooksSuite
{
    public const string Name = "AdoAsyncHooks";
}
