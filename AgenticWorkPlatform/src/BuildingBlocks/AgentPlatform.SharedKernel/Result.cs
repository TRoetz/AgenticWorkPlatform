namespace AgentPlatform.SharedKernel;

public sealed record ErrorInfo(string Code, string Message);

public readonly record struct Result<T>
{
    internal Result(T? value, ErrorInfo? error) => (Value, Error) = (value, error);

    public T? Value { get; }

    public ErrorInfo? Error { get; }

    public bool IsSuccess => Error is null;
}

public static class Result
{
    public static Result<T> Success<T>(T value) => new(value, null);

    public static Result<T> Failure<T>(ErrorInfo error) => new(default, error);

    public static Result<T> Failure<T>(string code, string message) => new(default, new ErrorInfo(code, message));
}
