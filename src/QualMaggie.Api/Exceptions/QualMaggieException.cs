namespace QualMaggie.Api.Exceptions;

/// <summary>
/// Base class for all domain-specific exceptions. Every thrown exception carries
/// an ErrorCode and a Context dictionary so the error sink record is actionable
/// — see Section 1.2 of the spec.
/// </summary>
public abstract class QualMaggieException : Exception
{
    public string ErrorCode { get; }
    public Dictionary<string, object?> Context { get; }

    protected QualMaggieException(string errorCode, string message, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
        Context = new Dictionary<string, object?>();
    }

    public QualMaggieException WithContext(string key, object? value)
    {
        Context[key] = value;
        return this;
    }
}

/// <summary>Errors during CSV import or data merge.</summary>
public sealed class DataImportException : QualMaggieException
{
    public DataImportException(string errorCode, string message, Exception? inner = null)
        : base(errorCode, message, inner) { }
}

/// <summary>Errors during indicator computation (overflow, divide-by-zero, etc.).</summary>
public sealed class IndicatorCalculationException : QualMaggieException
{
    public IndicatorCalculationException(string errorCode, string message, Exception? inner = null)
        : base(errorCode, message, inner) { }
}

/// <summary>Errors during backtest simulation.</summary>
public sealed class BacktestException : QualMaggieException
{
    public BacktestException(string errorCode, string message, Exception? inner = null)
        : base(errorCode, message, inner) { }
}

/// <summary>Errors during scanner pipeline.</summary>
public sealed class ScannerException : QualMaggieException
{
    public ScannerException(string errorCode, string message, Exception? inner = null)
        : base(errorCode, message, inner) { }
}

/// <summary>Configuration / startup errors.</summary>
public sealed class ConfigurationException : QualMaggieException
{
    public ConfigurationException(string errorCode, string message, Exception? inner = null)
        : base(errorCode, message, inner) { }
}

/// <summary>Errors from external data providers (Yahoo Finance, etc.).</summary>
public sealed class ExternalDataException : QualMaggieException
{
    public ExternalDataException(string errorCode, string message, Exception? inner = null)
        : base(errorCode, message, inner) { }
}

/// <summary>Request validation errors. Returned as HTTP 400.</summary>
public sealed class ValidationException : QualMaggieException
{
    public ValidationException(string errorCode, string message, Exception? inner = null)
        : base(errorCode, message, inner) { }
}

/// <summary>
/// Thrown when a long-running operation is requested while another is in progress.
/// Returned as HTTP 409. See Section 19.3 – Operation Mutex.
/// </summary>
public sealed class OperationInProgressException : QualMaggieException
{
    public string OperationName { get; }
    public DateTimeOffset StartedAt { get; }

    public OperationInProgressException(string operationName, DateTimeOffset startedAt)
        : base("OPERATION_IN_PROGRESS", $"Operation '{operationName}' started at {startedAt} is still running.")
    {
        OperationName = operationName;
        StartedAt = startedAt;
		WithContext("operationName", operationName);
		WithContext("startedAt",startedAt);
    }
}