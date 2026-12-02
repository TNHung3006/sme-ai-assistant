namespace SmeAssistant.SharedKernel.Common;

public class Result
{
    protected Result(bool isSuccess, string? errorCode, string? errorMessage)
    {
        if (isSuccess && (!string.IsNullOrWhiteSpace(errorCode) || !string.IsNullOrWhiteSpace(errorMessage)))
        {
            throw new ArgumentException("A successful result cannot have an error code or error message.");
        }

        if (!isSuccess && string.IsNullOrWhiteSpace(errorCode))
        {
            throw new ArgumentException("A failed result must have an error code.", nameof(errorCode));
        }

        IsSuccess = isSuccess;
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
    }

    public bool IsSuccess { get; }
    public bool IsFailure => !IsSuccess;
    public string? ErrorCode { get; }
    public string? ErrorMessage { get; }

    public static Result Success() => new(true, null, null);
    public static Result Failure(string errorCode, string errorMessage) => new(false, errorCode, errorMessage);
    public static Result<T> Success<T>(T value) => Result<T>.Success(value);
    public static Result<T> Failure<T>(string errorCode, string errorMessage) => Result<T>.Failure(errorCode, errorMessage);
}

public sealed class Result<T> : Result
{
    private Result(bool isSuccess, T? value, string? errorCode, string? errorMessage)
        : base(isSuccess, errorCode, errorMessage)
    {
        Value = value;
    }

    public T? Value { get; }

    public static Result<T> Success(T value) => new(true, value, null, null);
    public new static Result<T> Failure(string errorCode, string errorMessage) => new(false, default, errorCode, errorMessage);
}
