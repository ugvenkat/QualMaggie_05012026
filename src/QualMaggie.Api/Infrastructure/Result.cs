namespace QualMaggie.Api.Infrastructure;

/// <summary>
/// Discriminated result for expected (non-exceptional) failures. Per spec §1.5 rule 6:
/// "A malformed CSV row is not exceptional — it's expected. Return Result&lt;PriceDataRow, RowParseError&gt;
/// instead of throwing."
/// 
/// Use this when failures are part of the normal flow (parsing, validation, optional
/// lookups). Use exceptions for genuinely unexpected failures (DB connection lost, OOM).
/// 
/// IMPORTANT: a default-constructed Result is NOT valid. Always use Ok() or Fail().
/// </summary>
public readonly record struct Result<TValue, TError>
{
    public bool IsSuccess { get; }
    public TValue? Value { get; }
    public TError? Error { get; }

    private Result(bool isSuccess, TValue? value, TError? error)
    {
        IsSuccess = isSuccess;
        Value = value;
        Error = error;
    }

    public static Result<TValue, TError> Ok(TValue value) => new(true, value, default);
    public static Result<TValue, TError> Fail(TError error) => new(false, default, error);

    /// <summary>Pattern-friendly deconstruction: <c>var (ok, value, error) = result;</c></summary>
    public void Deconstruct(out bool isSuccess, out TValue? value, out TError? error)
    {
        isSuccess = IsSuccess;
        value = Value;
        error = Error;
    }
}