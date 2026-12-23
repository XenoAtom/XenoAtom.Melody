namespace XenoAtom.Melody.Linux;

/// <summary>
/// Validation and bounded NUL-termination helpers for UTF-8 Linux kernel paths.
/// </summary>
public static class LinuxPath
{
    /// <summary>
    /// Maximum Linux path length in bytes including the trailing NUL terminator (<c>PATH_MAX</c> = 4096).
    /// </summary>
    public const int MaxPathBytes = 4096;

    /// <summary>
    /// Maximum UTF-8 byte length of a path excluding the trailing NUL terminator.
    /// </summary>
    public const int MaxPathContentBytes = MaxPathBytes - 1;

    /// <summary>
    /// Validates a UTF-8 path slice for kernel syscall use (rejecting embedded NUL bytes and paths exceeding <see cref="MaxPathContentBytes"/>).
    /// </summary>
    /// <param name="path">The UTF-8 encoded path bytes without a trailing NUL.</param>
    /// <param name="allowEmpty">Whether an empty byte slice is permitted (for example, when <c>AT_EMPTY_PATH</c> is specified).</param>
    /// <param name="error">When this method returns <see langword="false"/>, receives the appropriate <see cref="LinuxError"/>.</param>
    /// <returns><see langword="true"/> if the path is valid; otherwise <see langword="false"/>.</returns>
    public static bool TryValidate(ReadOnlySpan<byte> path, bool allowEmpty, out LinuxError error)
    {
        if (path.IsEmpty && !allowEmpty)
        {
            error = LinuxError.NoSuchFileOrDirectory;
            return false;
        }

        if (path.Length > MaxPathContentBytes)
        {
            error = LinuxError.NameTooLong;
            return false;
        }

        if (path.IndexOf((byte)0) >= 0)
        {
            error = LinuxError.InvalidArgument;
            return false;
        }

        error = LinuxError.None;
        return true;
    }

    /// <summary>
    /// Validates and copies <paramref name="path"/> into <paramref name="destination"/> with a trailing NUL byte.
    /// </summary>
    /// <param name="path">The UTF-8 path bytes.</param>
    /// <param name="destination">Destination buffer of at least <c>path.Length + 1</c> bytes.</param>
    /// <param name="allowEmpty">Whether an empty path is permitted.</param>
    /// <param name="error">Receives the error if validation fails.</param>
    /// <returns><see langword="true"/> on success; otherwise <see langword="false"/>.</returns>
    public static bool TryCopyNullTerminated(
        ReadOnlySpan<byte> path,
        Span<byte> destination,
        bool allowEmpty,
        out LinuxError error)
    {
        if (!TryValidate(path, allowEmpty, out error))
        {
            return false;
        }

        if (destination.Length < path.Length + 1)
        {
            error = LinuxError.NameTooLong;
            return false;
        }

        path.CopyTo(destination);
        destination[path.Length] = 0;
        error = LinuxError.None;
        return true;
    }
}
