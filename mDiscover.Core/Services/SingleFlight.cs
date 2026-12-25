using System.Collections.Concurrent;

namespace mDiscover.Core.Services;

/// <summary>
/// Deduplicates concurrent async operations for the same key so only one in-flight call runs at a time,
/// while allowing individual callers to cancel their own wait without cancelling other waiters.
/// </summary>
public sealed class SingleFlight<TKey, TResult>(IEqualityComparer<TKey>? comparer = null)
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Lazy<Task<TResult>>> _inFlight =
        comparer != null ? new(comparer) : new();

    /// <summary>
    /// Joins an existing in-flight operation for <paramref name="key"/>, or starts a new one via <paramref name="factory"/>.
    /// </summary>
    public async Task<TResult> RunAsync(TKey key, Func<Task<TResult>> factory, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        var lazyTask = _inFlight.GetOrAdd(
            key,
            k => new Lazy<Task<TResult>>(() => RunAndCleanupAsync(k, factory), LazyThreadSafetyMode.ExecutionAndPublication));

        var task = lazyTask.Value;
        return ct.CanBeCanceled
            ? await task.WaitAsync(ct).ConfigureAwait(false)
            : await task.ConfigureAwait(false);
    }

    private async Task<TResult> RunAndCleanupAsync(TKey key, Func<Task<TResult>> factory)
    {
        try
        {
            return await factory().ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(key, out _);
        }
    }
}
