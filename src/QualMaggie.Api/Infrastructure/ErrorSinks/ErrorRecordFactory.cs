using QualMaggie.Api.Exceptions;

namespace QualMaggie.Api.Infrastructure.ErrorSinks;

/// <summary>
/// Helpers to build <see cref="ErrorRecord"/>s consistently. Used by the global
/// exception handler middleware and by services when they catch-and-record.
/// 
/// Centralizing this keeps the "shape" of every recorded error identical:
/// same source-naming convention, same context propagation from QualMaggieException.
/// </summary>
public static class ErrorRecordFactory
{
    /// <summary>
    /// Build an ErrorRecord from an exception. If the exception is a
    /// <see cref="QualMaggieException"/>, its ErrorCode and Context are
    /// preserved. Otherwise a generic INTERNAL_ERROR shape is used.
    /// </summary>
    public static ErrorRecord FromException(
        Exception ex,
        string severity,
        string source,
        string? correlationId = null)
    {
        var (code, context) = ex switch
        {
            QualMaggieException qe => (qe.ErrorCode, new Dictionary<string, object?>(qe.Context)),
            _                      => ("INTERNAL_ERROR", new Dictionary<string, object?>())
        };

        // Always include the exception type as a context hint.
        context["exceptionType"] = ex.GetType().FullName;

        if (ex.InnerException is not null)
            context["innerException"] = ex.InnerException.Message;

        return new ErrorRecord(
            OccurredAt:    DateTimeOffset.UtcNow,
            Severity:      severity,
            ErrorCode:     code,
            Source:        source,
            Message:       ex.Message,
            StackTrace:    ex.StackTrace,
            Context:       context,
            CorrelationId: correlationId);
    }

    /// <summary>
    /// Build an ErrorRecord from an exception that bubbled up to the global
    /// ASP.NET Core exception handler. The HttpContext-aware version captures
    /// the request method/path so log searches by URL work.
    /// </summary>
    public static ErrorRecord FromHttpException(Exception ex, HttpContext httpCtx)
    {
        var rec = FromException(
            ex,
            severity: Severity.Fatal,
            source: $"HTTP {httpCtx.Request.Method} {httpCtx.Request.Path}",
            correlationId: httpCtx.TraceIdentifier);

        // Mutate-in-place is fine here - we just built the dictionary.
        rec.Context["requestMethod"] = httpCtx.Request.Method;
        rec.Context["requestPath"] = httpCtx.Request.Path.Value;
        rec.Context["requestQuery"] = httpCtx.Request.QueryString.HasValue
            ? httpCtx.Request.QueryString.Value
            : null;

        return rec;
    }
}