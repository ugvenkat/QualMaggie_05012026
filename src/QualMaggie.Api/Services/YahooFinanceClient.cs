using System;
using System.Net;
using System.Net.Http.Headers;
using QualMaggie.Api.Exceptions;

namespace QualMaggie.Api.Services;

/// <summary>
/// Thin <see cref="HttpClient"/> wrapper for the Yahoo Finance v8/v10 APIs.
/// Encapsulates the URL construction, exponential backoff, and 429/5xx
/// handling so <see cref="DataUpdaterService"/> and 
/// <see cref="EarningsUpdaterService"/> can focus on parsing.
/// 
/// <para>
/// Rate limit policy (per spec §1.6 + Appendix B):
/// - Soft target of 5 requests/second per IP - caller is responsible for
///   throttling between calls (we don't enforce a queue here).
/// - Per-request: HTTP 429 -> exponential backoff (1s, 2s, 4s, 8s, 16s),
///   5 retries max, then throw.
/// - Per-request: HTTP 5xx -> same retry policy as 429 (transient).
/// - Per-request: network timeout -> retry once, then throw.
/// </para>
/// 
/// <para>
/// All decoded response bodies are returned as raw strings; parsing is the
/// caller's responsibility.
/// </para>
/// </summary>
public sealed class YahooFinanceClient
{
    private const string ClientName = "YahooFinance";
    private const int MaxRetries = 5;

    private readonly IHttpClientFactory _factory;
    private readonly ILogger<YahooFinanceClient> _logger;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public YahooFinanceClient(IHttpClientFactory factory, ILogger<YahooFinanceClient> logger)
        : this(factory, logger, Task.Delay)
    { }

    /// <summary>
    /// Test-only ctor - overrides <see cref="Task.Delay(TimeSpan, CancellationToken)"/>
    /// so backoff retries don't actually wait during tests.
    /// </summary>
    internal YahooFinanceClient(
        IHttpClientFactory factory,
        ILogger<YahooFinanceClient> logger,
        Func<TimeSpan, CancellationToken, Task> delay)
    {
        _factory = factory;
        _logger = logger;
        _delay = delay;
    }

    /// <summary>
    /// Fetch daily OHLC bars for a symbol from the v8/finance/chart endpoint.
    /// 
    /// Returns the raw JSON body. Caller parses it via
    /// <see cref="YahooChartResponseParser"/>.
    /// </summary>
    public Task<string> GetChartAsync(
        string symbol,
        DateOnly startDate,
        DateOnly endDate,
        CancellationToken ct = default)
    {
        // Convert calendar dates to Unix-seconds at UTC midnight. Yahoo
        // tolerates this for daily-resolution data per Appendix B.
        long period1 = new DateTimeOffset(startDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();
        long period2 = new DateTimeOffset(endDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeSeconds();

        var path = $"v8/finance/chart/{Uri.EscapeDataString(symbol)}?" +
                   $"period1={period1}&" +
                   $"period2={period2}&" +
                   $"interval=1d&" +
                   $"events=split,div&" +
                   $"includePrePost=false";

        return GetWithBackoffAsync(symbol, path, ct);
    }

    /// <summary>
    /// Fetch the quoteSummary modules used for earnings-date scraping.
    /// 
    /// The earnings/calendarEvents endpoint surfaces quarterly history and
    /// upcoming events. Yahoo undocuments this and the response shape may
    /// shift; <see cref="YahooEarningsResponseParser"/> tolerates missing
    /// modules and returns whatever dates it can extract.
    /// </summary>
    public Task<string> GetEarningsAsync(string symbol, CancellationToken ct = default)
    {
        var path = $"v10/finance/quoteSummary/{Uri.EscapeDataString(symbol)}?" +
                   $"modules=earnings,calendarEvents";
        return GetWithBackoffAsync(symbol, path, ct);
    }

    public Task<string> GetFundamentalsAsync(string symbol, CancellationToken ct = default)
    {         
        var path = $"v10/finance/quoteSummary/{Uri.EscapeDataString(symbol)}?" +
                   $"modules=defaultKeyStatistics,financialData";
        return GetWithBackoffAsync(symbol, path, ct);
    }

    // ---------- Internals ----------

    private async Task<string> GetWithBackoffAsync(string symbol, string path, CancellationToken ct)
    {
        var http = _factory.CreateClient(ClientName);

        for (int attempt = 0; attempt < MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            HttpResponseMessage? response = null;
            try
            {
                response = await http.GetAsync(path, ct);
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                // Timeout (NOT a user cancellation). Retry once if we still have budget.
                _logger.LogWarning("Yahoo Finance timeout for {Symbol} (attempt {Attempt})", symbol, attempt + 1);
                await BackoffAsync(attempt, ct);
                continue;
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.OK)
                    return await response.Content.ReadAsStringAsync(ct);

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    _logger.LogWarning(
                        "Yahoo Finance HTTP {Status} for {Symbol} (attempt {Attempt})",
                        (int)response.StatusCode, symbol, attempt + 1);

                    // Honor Retry-After if present, else exponential backoff
                    var retryAfter = response.Headers.RetryAfter;
                    var hint = ToTimeSpan(retryAfter);
                    if (hint.HasValue)
                        await _delay(hint.Value, ct);
                    else
                        await BackoffAsync(attempt, ct);
                    
                    continue;
                }

                // Other 4xx: not retryable
                throw new ExternalDataException(
                    $"YFINANCE_HTTP_{(int)response.StatusCode}",
                    $"Yahoo Finance returned HTTP {(int)response.StatusCode} for {symbol}.")
                    .WithContext("symbol", symbol)
                    .WithContext("statusCode", (int)response.StatusCode);
            }
        }

        throw new ExternalDataException(
            "YFINANCE_RATE_LIMITED",
            $"Yahoo Finance request for {symbol} failed after {MaxRetries} retries (rate-limited or transient).")
            .WithContext("symbol", symbol);
    }

    private async Task BackoffAsync(int attempt, CancellationToken ct)
    {
        // 1s, 2s, 4s, 8s, 16s
        var seconds = Math.Pow(2, attempt);
        await _delay(TimeSpan.FromSeconds(seconds), ct);
    }

    private static TimeSpan? ToTimeSpan(RetryConditionHeaderValue? retryAfter)
    {
        if (retryAfter is null) return null;
        if (retryAfter.Delta.HasValue) return retryAfter.Delta.Value;
        if (retryAfter.Date.HasValue)
        {
            var delta = retryAfter.Date.Value - DateTimeOffset.UtcNow;
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }
        return null;
    }
}