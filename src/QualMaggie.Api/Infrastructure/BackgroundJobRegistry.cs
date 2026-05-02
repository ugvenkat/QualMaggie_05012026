using System.Collections.Concurrent;

namespace QualMaggie.Api.Infrastructure;

/// <summary>
/// Singleton registry of <see cref="CancellationTokenSource"/>s keyed by job
/// key, so a cancel endpoint can find and cancel a running background task.
/// 
/// <para>
/// Job-key convention: <c>"{operationType}:{id}"</c>, e.g. <c>"backtest:42"</c>,
/// or <c>"merge:abc-123"</c>. One registry serves every long-running operation.
/// </para>
/// 
/// <para>
/// Thread safety: backed by <see cref="ConcurrentDictionary{TKey, TValue}"/>
/// so concurrent registers/cancels/unregisters from different request scopes
/// are safe. Disposal of the CTS happens once, in <see cref="Unregister"/>.
/// </para>
/// </summary>
public sealed class BackgroundJobRegistry
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _sources = new();

    /// <summary>
    /// Atomic create-and-register. Returns the CTS so the caller can pass
    /// <c>cts.Token</c> to <c>Task.Run</c>. Throws if the key is already
    /// registered (caller must <see cref="Unregister"/> first if it's a retry).
    /// </summary>
    public CancellationTokenSource Register(string jobKey)
    {
        var cts = new CancellationTokenSource();
        if (!_sources.TryAdd(jobKey, cts))
        {
            cts.Dispose();
            throw new InvalidOperationException($"Job '{jobKey}' is already registered.");
        }
        return cts;
    }

    /// <summary>
    /// Request cancellation. Returns true if a CTS was found and cancelled.
    /// Safe to call from a different request scope (e.g. a cancel endpoint).
    /// </summary>
    public bool TryCancel(string jobKey)
    {
        if (!_sources.TryGetValue(jobKey, out var cts)) return false;
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { /* already disposed in Unregister; cancel is a no-op */ }
        return true;
    }

    /// <summary>
    /// Remove the registration and dispose the CTS. Call from the
    /// background task's <c>finally</c> block.
    /// </summary>
    public void Unregister(string jobKey)
    {
        if (_sources.TryRemove(jobKey, out var cts))
        {
            cts.Dispose();
        }
    }

    /// <summary>True if the registry has an entry for this job key.</summary>
    public bool IsRunning(string jobKey) => _sources.ContainsKey(jobKey);
}