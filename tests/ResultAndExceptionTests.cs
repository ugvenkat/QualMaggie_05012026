using FluentAssertions;
using QualMaggie.Api.Exceptions;
using QualMaggie.Api.Infrastructure;
using Xunit;

namespace QualMaggie.Api.Tests.Infrastructure;

/// <summary>
/// Unit tests for <see cref="Result{TValue,TError}"/> discriminated union.
/// </summary>
public class ResultTests
{
    [Fact]
    public void Ok_IsSuccess_IsTrue()
    {
        var result = Result<int, string>.Ok(42);
        result.IsSuccess.Should().BeTrue();
        result.Value.Should().Be(42);
        result.Error.Should().BeNull();
    }

    [Fact]
    public void Fail_IsSuccess_IsFalse()
    {
        var result = Result<int, string>.Fail("something went wrong");
        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Be("something went wrong");
        result.Value.Should().Be(default);
    }

    [Fact]
    public void Deconstruct_OkResult_CorrectValues()
    {
        var result = Result<string, int>.Ok("hello");
        var (isSuccess, value, error) = result;

        isSuccess.Should().BeTrue();
        value.Should().Be("hello");
        error.Should().Be(default);
    }

    [Fact]
    public void Deconstruct_FailResult_CorrectValues()
    {
        var result = Result<string, int>.Fail(99);
        var (isSuccess, value, error) = result;

        isSuccess.Should().BeFalse();
        value.Should().BeNull();
        error.Should().Be(99);
    }

    [Fact]
    public void Ok_WithReferenceType_PreservesReference()
    {
        var obj = new List<int> { 1, 2, 3 };
        var result = Result<List<int>, string>.Ok(obj);
        result.Value.Should().BeSameAs(obj);
    }

    [Fact]
    public void Fail_WithNullError_IsStillFailure()
    {
        var result = Result<int, string?>.Fail(null);
        result.IsSuccess.Should().BeFalse();
        result.Error.Should().BeNull();
    }
}

/// <summary>
/// Unit tests for <see cref="QualMaggieException"/> hierarchy –
/// ErrorCode propagation, Context dictionary, and WithContext fluent builder.
/// </summary>
public class QualMaggieExceptionTests
{
    [Fact]
    public void DataImportException_ErrorCode_IsPreserved()
    {
        var ex = new DataImportException("CSV_PARSE_ERROR", "bad row");
        ex.ErrorCode.Should().Be("CSV_PARSE_ERROR");
        ex.Message.Should().Be("bad row");
    }

    [Fact]
    public void WithContext_AddsKeyValuePair()
    {
        var ex = new DataImportException("ERR", "msg");
        ex.WithContext("ticker", "AAPL");
        ex.Context.Should().ContainKey("ticker");
        ex.Context["ticker"].Should().Be("AAPL");
    }

    [Fact]
    public void WithContext_ReturnsTheSameException_ForChaining()
    {
        var ex = new DataImportException("ERR", "msg");
        var returned = ex.WithContext("k", "v");
        returned.Should().BeSameAs(ex);
    }

    [Fact]
    public void WithContext_OverwritesExistingKey()
    {
        var ex = new DataImportException("ERR", "msg");
        ex.WithContext("key", "first");
        ex.WithContext("key", "second");
        ex.Context["key"].Should().Be("second");
    }

    [Fact]
    public void IndicatorCalculationException_CarriesInnerException()
    {
        var inner = new InvalidOperationException("inner");
        var ex = new IndicatorCalculationException("CALC_ERR", "outer", inner);
        ex.InnerException.Should().BeSameAs(inner);
    }

    [Fact]
    public void OperationInProgressException_SetsContextAutomatically()
    {
        var startedAt = DateTimeOffset.UtcNow;
        var ex = new OperationInProgressException("Backtest", startedAt);

        ex.ErrorCode.Should().Be("OPERATION_IN_PROGRESS");
        ex.OperationName.Should().Be("Backtest");
        ex.StartedAt.Should().Be(startedAt);
        ex.Context.Should().ContainKey("operationName");
        ex.Context.Should().ContainKey("startedAt");
    }

    [Fact]
    public void BacktestException_IsSubclassOfQualMaggieException()
    {
        var ex = new BacktestException("BT_ERR", "backtest failed");
        ex.Should().BeAssignableTo<QualMaggieException>();
    }

    [Fact]
    public void ValidationException_IsSubclassOfQualMaggieException()
    {
        var ex = new ValidationException("VALIDATION_ERR", "invalid input");
        ex.Should().BeAssignableTo<QualMaggieException>();
    }

    [Theory]
    [InlineData("SCAN_ERR")]
    [InlineData("CONFIG_ERR")]
    [InlineData("EXT_DATA_ERR")]
    public void AllExceptionTypes_PreserveErrorCode(string errorCode)
    {
        QualMaggieException ex = errorCode switch
        {
            "SCAN_ERR"     => new ScannerException(errorCode, "msg"),
            "CONFIG_ERR"   => new ConfigurationException(errorCode, "msg"),
            "EXT_DATA_ERR" => new ExternalDataException(errorCode, "msg"),
            _              => throw new InvalidOperationException()
        };

        ex.ErrorCode.Should().Be(errorCode);
    }

    [Fact]
    public void Context_InitiallyEmpty()
    {
        var ex = new DataImportException("ERR", "msg");
        ex.Context.Should().BeEmpty();
    }
}
