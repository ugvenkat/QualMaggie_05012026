using QualMaggie.Api.Exceptions;

namespace QualMaggie.Api.Infrastructure;

/// <summary>
/// Process-wide mutex guarding all long-running data-mutating operations. A
/// single <see cref="SemaphoreSlim"/> with capacity 1; concurrent attempts
/// fail-fast with <see cref="OperationInProgressException"/> instead of
/// queuing or racing — see spec §19.3.
/// 
/// <para>
/// Operations under the mutex (data-mutating, long-running):
/// <c>RunBacktest</c>, <c>UpdatePrices</c>, <c>UpdateEarnings</c>,
/// <c>ImportCsv</c>, <c>ImportFolder</c>, <c>MergeCsvs</c>, <c>Backfill</c>,
/// <c>SoftReset</c>, <c>HardReset</c>, <c>MorningRoutine</c>.
/// </para>
/// 
/// <para>
/// Operations explicitly NOT under the mutex: all <c>GET</c> endpoints,
/// <c>POST /api/settings</c>, and <c>POST /api/backtest/{id}/cancel</c> —
/// the cancel endpoint must remain responsive while a long op holds the lock.
/// </para>
/// 
/// <para>
/// Static by design — the lock state is process-wide singleton-by-nature, so
/// DI registration would just add ceremony without changing semantics. Tests
/// that need a fresh state between runs call <see cref="Reset"/>.
/// </para>
/// </summary>
public static class GlobalOperationLock
{
    private static readonly SemaphoreSlim _lock = new(1, 1);
    private static string? _currentOperation;
    private static DateTimeOffset _startedAt;

    /// <summary>
    /// Acquire the mutex. Returns an <see cref="IDisposable"/> the caller
    /// should <see cref="Dispose"/> (typically via <c>using</c>) to release.
    /// </summary>
    /// <exception cref="OperationInProgressException">
    /// Thrown immediately (no queuing) when another operation already holds
    /// the lock. The exception carries the in-flight operation's name and
    /// start time so the API can return HTTP 409 with useful detail.
    /// </exception>
    public static async Task<IDisposable> AcquireAsync(string operationName, CancellationToken ct)
    {
        // WaitAsync(0, ct) — zero-timeout, no queuing. Either we get the
        // mutex now or we raise immediately.
        if (!await _lock.WaitAsync(0, ct))
        {
            throw new OperationInProgressException(_currentOperation ?? "Unknown", _startedAt);
        }

        _currentOperation = operationName;
        _startedAt = DateTimeOffset.UtcNow;
        return new Releaser();
    }

    /// <summary>
    /// Test-only reset. Production code must NEVER call this — it would
    /// release the lock without going through the <see cref="IDisposable"/>
    /// contract.
    /// </summary>
    internal static void Reset()
    {
        _currentOperation = null;
        _startedAt = default;
        // Drain any holders. WaitAsync(0) returns false if not held.
        while (_lock.CurrentCount == 0) _lock.Release();
    }

    private sealed class Releaser : IDisposable
    {
        private int _disposed; // 0 = active, 1 = released. Idempotent.

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _currentOperation = null;
            _lock.Release();
        }
    }
}