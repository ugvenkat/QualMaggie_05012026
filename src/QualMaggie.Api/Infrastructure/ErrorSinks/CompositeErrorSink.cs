using System.Collections.Concurrent;

namespace QualMaggie.Api.Infrastructure.ErrorSinks
{
    /// <summary>
    /// Broadcasts each ErrorRecord to every wrapped sink. Failures in one sink do
    /// NOT prevent others from receiving the record - sinks are isolated.
    /// </summary>
    /// <para>
    /// Used in "Both" mode (the recommended production setting): writes to both the
    /// flat-file sink and the database sink, so an error during a DB outage still
    /// lands on disk.
    /// </para>
    /// <para>
    /// Errors are awaited sequentially rather than via Task.WhenAll: If both sinks
    /// share resource contention (e.g., the DB sink hangs), we don't want one slow
    /// sink keeping the other's task buffer alive longer than needed. At our scale
    /// the latency cost is irrelevant.
    /// </para>
    /// <para>
    /// CODE_REVIEW.md §3.6 per-sink failure suppression. The naive
    /// "log every failure at Warning" pattern produces unbounded log spam
    /// during an extended outage (e.g., a 30-minute DB blip
    /// during which every scan-tick fires). The suppression policy here
    /// gives operators bounded, useful signal.
    /// <list type="bullet">
    /// <item>The FIRST failure in a streak (consecutive failures since the
    /// last success) logs at Warning with full exception details. This
    /// is the alert-worthy event.</item>
    /// <item>Subsequent failures in the same streak log at Debug only - the
    /// trace is preserved for debugging but doesn't spam Warning.</item>
    /// <item>Every (see cref="MilestoneSuppressedCount"/>) consecutive failures
    /// (default 100) emits a roll-up Warning with the running count, so
    /// a long outage stays visible without pinging on every record.</item>
    /// <item>A successful call after a failure streak logs at Information
    /// with the count of suppressed failures, making recovery visible.</item>
    /// </list>
    /// </para>
    /// </summary>
    public sealed class CompositeErrorSink : IErrorSink
    {
        /// <summary>
        /// After this many consecutive failures of the same sink, log a roll-up
        /// Warning with the running count. Tunable for tests; production callers
        /// use the default.
        /// </summary>
        internal const int MilestoneSuppressedCount = 100;

        private readonly IErrorSink[] _sinks;
        private readonly ILogger<CompositeErrorSink> _log;

        /// <summary>
        /// Per-sink-type counter of consecutive failures since the last success.
        /// Keyed by sink concrete type so two instances of the same sink class
        /// would share a counter (acceptable - DI gives one of each in practice;
        /// the counter is per-CompositeErrorSink-instance regardless).
        /// </summary>
        private readonly ConcurrentDictionary<Type, int> _consecutiveFailures = new();

        public CompositeErrorSink(ILogger<CompositeErrorSink> log, params IErrorSink[] sinks)
        {
            if (sinks is null || sinks.Length == 0)
                throw new ArgumentException("CompositeErrorSink requires at least one inner sink.", nameof(sinks));

            _sinks = sinks;
            _log = log;
        }

        public async Task RecordAsync(ErrorRecord record, CancellationToken ct = default)
        {
            foreach (var sink in _sinks)
            {
                var sinkType = sink.GetType();
                try
                {
                    await sink.RecordAsync(record, ct).ConfigureAwait(false);
                    OnSinkSuccess(sinkType);
                }
                catch (Exception ex)
                {
                    // Per the IErrorSink contract, individual sinks shouldn't throw.
                    // If one does anyway, swallow it here so the next sink still gets
                    // called. The suppression policy decides what to log.
                    OnSinkFailure(sinkType, ex, record);
                }
            }
        }

        /// <summary>
        /// Record a successful call. If the sink had a failure streak, emit a
        /// recovery Information line and reset the counter.
        /// </summary>
        private void OnSinkSuccess(Type sinkType)
        {
            // Take the prior count and reset to 0 atomically. If TryRemove fails
            // no entry was ever added (i.e. first call ever, or already at 0),
            // there's nothing to log.
            if (_consecutiveFailures.TryRemove(sinkType, out var priorStreak) && priorStreak > 0)
            {
                _log.LogInformation(
                    "CompositeErrorSink: inner sink {SinkType} recovered after {SuppressedCount} consecutive failures.",
                    sinkType.Name, priorStreak);
            }
        }

        /// <summary>
        /// Record a failed call. Logs at Warning on first failure of a streak,
        /// at Debug on subsequent failures, and at Warning again on every
        /// <see cref="MilestoneSuppressedCount"/>-th failure.
        /// </summary>
        private void OnSinkFailure(Type sinkType, Exception ex, ErrorRecord record)
        {
            // Atomically increment the per-sink counter. AddOrUpdate gives us
            // both "create if absent" and "increment if present" in one call.
            var newCount = _consecutiveFailures.AddOrUpdate(
                sinkType,
                addValueFactory: _ => 1,
                updateValueFactory: (_, prior) => prior + 1);

            if (newCount == 1)
            {
                _log.LogWarning(ex,
                    "CompositeErrorSink: inner sink {SinkType} threw while recording {ErrorCode}. " +
                    "Continuing to remaining sinks. Subsequent failures from this sink will be " +
                    "suppressed at Debug until it recovers.",
                    sinkType.Name, record.ErrorCode);
            }
            else if (newCount % MilestoneSuppressedCount == 0)
            {
                // Roll-up at every 100th consecutive failure. Keeps long outages
                // visible without polluting Warning on every individual record.
                _log.LogWarning(ex,
                    "CompositeErrorSink: inner sink {SinkType} has now failed {ConsecutiveFailures} " +
                    "consecutive times (most recent ErrorCode: {ErrorCode}).",
                    sinkType.Name, newCount, record.ErrorCode);
            }
            else
            { 
                _log.LogDebug(ex,
                      "CompositeErrorSink: inner sink {SinkType} failed (streak: {ConsecutiveFailures}, " +
                      "ErrorCode: {ErrorCode}).",
                      sinkType.Name, newCount, record.ErrorCode);
            }
        }
    }
}
