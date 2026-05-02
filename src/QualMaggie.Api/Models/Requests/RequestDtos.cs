using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;

namespace QualMaggie.Api.Models.Requests;

/// <summary>POST /api/data/import-csv (multipart/form-data).</summary>
public sealed record ImportCsvRequest(
    [property: Required] IFormFile File);

/// <summary>POST /api/data/backfill - backfill price data from a given start date.</summary>
public sealed record BackfillRequest(
    [property: Required] DateOnly StartDate,
    DateOnly? EndDate = null,
    string[]? Symbols = null);

/// <summary>POST /api/data/macro-events - add a macro event date.</summary>
public sealed record MacroEventRequest(
    [property: Required] DateOnly EventDate,
    [property: Required, StringLength(50, MinimumLength = 1)] string EventName);

/// <summary>POST /api/data/hard-reset - requires literal "CONFIRM".</summary>
public sealed record HardResetRequest(
    [property: Required, RegularExpression("^CONFIRM$",
        ErrorMessage = "confirmation must be the literal string 'CONFIRM'")]
    string Confirmation);

/// <summary>POST /api/scan/run - null AsOfDate means latest available.</summary>
public sealed record ScanRequest(DateOnly? AsOfDate = null);

/// <summary>POST /api/backtest/run - start a new backtest run.</summary>
public sealed record BacktestRunRequest(
    [property: Required, StringLength(100, MinimumLength = 1)] string RunName,
    [property: Required] DateOnly StartDate,
    [property: Required] DateOnly EndDate,
    decimal? InitialCapital = null);