namespace WayCargo.BuildingBlocks.Application;

public sealed class Result
{
    private readonly Error? _error;

    private Result(Error? error)
    {
        _error = error;
    }

    public bool IsSuccess => _error is null;
    public Error Error => _error ?? throw new InvalidOperationException("The result succeeded.");

    public static Result Success() => new(null);

    public static Result Failure(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(error);
    }
}

public sealed class Result<T>
{
    private readonly T? _value;
    private readonly Error? _error;

    private Result(T? value, Error? error)
    {
        _value = value;
        _error = error;
    }

    public bool IsSuccess => _error is null;
    public T Value => IsSuccess ? _value! : throw new InvalidOperationException("The result failed.");
    public Error Error => _error ?? throw new InvalidOperationException("The result succeeded.");

    public static Result<T> Success(T value) => new(value, null);

    public static Result<T> Failure(Error error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(default, error);
    }
}
