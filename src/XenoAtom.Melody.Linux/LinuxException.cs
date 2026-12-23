namespace XenoAtom.Melody.Linux;

/// <summary>
/// Exception thrown when a Linux UAPI operation fails and the caller opts into exception-based handling.
/// </summary>
public sealed class LinuxException : Exception
{
    /// <summary>
    /// Initializes a new instance of <see cref="LinuxException"/> with the specified Linux error.
    /// </summary>
    /// <param name="error">The Linux kernel error.</param>
    public LinuxException(LinuxError error)
        : base($"Linux syscall failed with {error}.")
    {
        Error = error;
    }

    /// <summary>
    /// Initializes a new instance of <see cref="LinuxException"/> with the specified Linux error and operation name.
    /// </summary>
    /// <param name="error">The Linux kernel error.</param>
    /// <param name="operation">Optional operation or syscall name for diagnostics.</param>
    public LinuxException(LinuxError error, string? operation)
        : base(string.IsNullOrEmpty(operation)
            ? $"Linux syscall failed with {error}."
            : $"Linux operation '{operation}' failed with {error}.")
    {
        Error = error;
        Operation = operation;
    }

    /// <summary>
    /// Gets the Linux kernel error associated with this exception.
    /// </summary>
    public LinuxError Error { get; }

    /// <summary>
    /// Gets the optional operation name associated with this failure.
    /// </summary>
    public string? Operation { get; }
}
