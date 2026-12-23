using System.Diagnostics.CodeAnalysis;

namespace XenoAtom.Melody.Linux;

/// <summary>
/// Represents the result of a Linux UAPI operation that returns no value on success.
/// </summary>
public readonly struct LinuxResult : IEquatable<LinuxResult>
{
    private readonly int _errorCode;

    private LinuxResult(int errorCode)
    {
        _errorCode = errorCode;
    }

    /// <summary>
    /// Gets a successful <see cref="LinuxResult"/>.
    /// </summary>
    public static LinuxResult Success => default;

    /// <summary>
    /// Gets a value indicating whether the operation succeeded.
    /// </summary>
    public bool IsSuccess => _errorCode == 0;

    /// <summary>
    /// Gets a value indicating whether the operation failed.
    /// </summary>
    public bool IsError => _errorCode != 0;

    /// <summary>
    /// Gets the Linux error code (<see cref="LinuxError.None"/> when <see cref="IsSuccess"/> is <see langword="true"/>).
    /// </summary>
    public LinuxError Error => new(_errorCode);

    /// <summary>
    /// Creates a failed <see cref="LinuxResult"/> for the specified error.
    /// </summary>
    /// <param name="error">The non-zero Linux error.</param>
    /// <returns>A failed <see cref="LinuxResult"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="error"/> has code &lt;= 0.</exception>
    public static LinuxResult Failure(LinuxError error)
    {
        if (error.Code <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(error), "Linux error code must be positive.");
        }

        return new LinuxResult(error.Code);
    }

    /// <summary>
    /// Converts a raw Linux kernel syscall return value to a <see cref="LinuxResult"/>.
    /// </summary>
    /// <param name="rawResult">The raw signed return value from the kernel.</param>
    /// <returns><see cref="Success"/> if not in the kernel error range; otherwise a failed result.</returns>
    public static LinuxResult FromRaw(nint rawResult) =>
        LinuxError.TryGetError(rawResult, out var error) ? new LinuxResult(error.Code) : Success;

    /// <summary>
    /// Throws a <see cref="LinuxException"/> if this result represents a failure.
    /// </summary>
    /// <param name="operation">Optional operation name for exception diagnostics.</param>
    /// <exception cref="LinuxException">Thrown when <see cref="IsError"/> is <see langword="true"/>.</exception>
    public void ThrowIfError(string? operation = null)
    {
        if (_errorCode != 0)
        {
            throw new LinuxException(new LinuxError(_errorCode), operation);
        }
    }

    /// <summary>
    /// Implicitly converts a <see cref="LinuxError"/> to a failed <see cref="LinuxResult"/>.
    /// </summary>
    public static implicit operator LinuxResult(LinuxError error) => Failure(error);

    /// <inheritdoc />
    public bool Equals(LinuxResult other) => _errorCode == other._errorCode;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is LinuxResult other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => _errorCode;

    /// <summary>Determines whether two results are equal.</summary>
    public static bool operator ==(LinuxResult left, LinuxResult right) => left.Equals(right);

    /// <summary>Determines whether two results are not equal.</summary>
    public static bool operator !=(LinuxResult left, LinuxResult right) => !left.Equals(right);

    /// <inheritdoc />
    public override string ToString() => IsSuccess ? "Success" : $"Error({Error})";
}

/// <summary>
/// Represents the value-type result of a Linux UAPI operation returning <typeparamref name="T"/> on success.
/// </summary>
/// <typeparam name="T">The result value type on success.</typeparam>
public readonly struct LinuxResult<T>
{
    private readonly T _value;
    private readonly int _errorCode;

    private LinuxResult(T value)
    {
        _value = value;
        _errorCode = 0;
    }

    private LinuxResult(int errorCode)
    {
        _value = default!;
        _errorCode = errorCode;
    }

    /// <summary>
    /// Gets a value indicating whether the operation succeeded.
    /// </summary>
    public bool IsSuccess => _errorCode == 0;

    /// <summary>
    /// Gets a value indicating whether the operation failed.
    /// </summary>
    public bool IsError => _errorCode != 0;

    /// <summary>
    /// Gets the Linux error (<see cref="LinuxError.None"/> when <see cref="IsSuccess"/> is <see langword="true"/>).
    /// </summary>
    public LinuxError Error => new(_errorCode);

    /// <summary>
    /// Gets the result value when <see cref="IsSuccess"/> is <see langword="true"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown when <see cref="IsError"/> is <see langword="true"/>.</exception>
    public T Value => _errorCode == 0
        ? _value
        : throw new InvalidOperationException($"Cannot access Value on a failed LinuxResult ({Error}).");

    /// <summary>
    /// Creates a successful result containing <paramref name="value"/>.
    /// </summary>
    /// <param name="value">The success value.</param>
    /// <returns>A successful <see cref="LinuxResult{T}"/>.</returns>
    public static LinuxResult<T> Success(T value) => new(value);

    /// <summary>
    /// Creates a failed result for the specified error.
    /// </summary>
    /// <param name="error">The non-zero Linux error.</param>
    /// <returns>A failed <see cref="LinuxResult{T}"/>.</returns>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="error"/> has code &lt;= 0.</exception>
    public static LinuxResult<T> Failure(LinuxError error)
    {
        if (error.Code <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(error), "Linux error code must be positive.");
        }

        return new LinuxResult<T>(error.Code);
    }

    /// <summary>
    /// Attempts to get the success value without throwing.
    /// </summary>
    /// <param name="value">When this method returns <see langword="true"/>, receives the success value.</param>
    /// <returns><see langword="true"/> if this result is successful; otherwise <see langword="false"/>.</returns>
    public bool TryGetValue([MaybeNullWhen(false)] out T value)
    {
        if (_errorCode == 0)
        {
            value = _value;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>
    /// Returns the success value or throws <see cref="LinuxException"/> on failure.
    /// </summary>
    /// <param name="operation">Optional operation name for exception diagnostics.</param>
    /// <returns>The success value.</returns>
    /// <exception cref="LinuxException">Thrown when <see cref="IsError"/> is <see langword="true"/>.</exception>
    public T ThrowIfError(string? operation = null)
    {
        if (_errorCode != 0)
        {
            throw new LinuxException(new LinuxError(_errorCode), operation);
        }

        return _value;
    }

    /// <summary>
    /// Implicitly converts a <see cref="LinuxError"/> into a failed <see cref="LinuxResult{T}"/>.
    /// </summary>
    public static implicit operator LinuxResult<T>(LinuxError error) => Failure(error);

    /// <inheritdoc />
    public override string ToString() => IsSuccess ? $"Success({_value})" : $"Error({Error})";
}
