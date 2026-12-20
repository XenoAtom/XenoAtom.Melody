// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Emits the generation-bound readiness token (<c>MELODY_READY:&lt;generationId&gt;\n</c>) expected by
/// <see cref="SupervisedProcess.WaitForReadiness"/> over the inherited readiness pipe FD (<c>MELODY_READY_FD</c>)
/// or an injected test stream/writer. Guarantees at-most-once emission and owns the inherited pipe FD until disposal.
/// </summary>
public sealed class ReadinessSignaler : IDisposable
{
    /// <summary>Environment variable carrying the active generation ID from PID 1.</summary>
    public const string GenerationEnvVar = "MELODY_GENERATION";

    /// <summary>Environment variable carrying the inherited readiness pipe FD number from PID 1.</summary>
    public const string ReadyFdEnvVar = "MELODY_READY_FD";

    private readonly string _generationId;
    private readonly int? _linuxReadyFd;
    private readonly Stream? _targetStream;
    private readonly bool _leaveStreamOpen;
    private readonly BoundedRingLogger? _logger;
    private int _signaled;
    private readonly object _lock = new();
    private bool _attempted;
    private int _closed;

    /// <summary>
    /// Initializes a new <see cref="ReadinessSignaler"/> targeting an inherited Linux file descriptor.
    /// </summary>
    /// <param name="generationId">Active generation identifier.</param>
    /// <param name="linuxReadyFd">Inherited readiness pipe file descriptor (e.g. FD 3), or <see langword="null"/> when running standalone.</param>
    /// <param name="logger">Optional diagnostic logger.</param>
    /// <exception cref="ArgumentException">The generation identifier is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The descriptor is a standard stream or negative.</exception>
    public ReadinessSignaler(string generationId, int? linuxReadyFd, BoundedRingLogger? logger = null)
    {
        DefaultPolicyFactory.ValidateGenerationId(generationId);
        if (linuxReadyFd is < 3)
        {
            throw new ArgumentOutOfRangeException(nameof(linuxReadyFd), "Readiness must not own a standard descriptor.");
        }
        _generationId = generationId;
        _linuxReadyFd = linuxReadyFd;
        _logger = logger;
    }

    /// <summary>
    /// Initializes a new <see cref="ReadinessSignaler"/> targeting a managed <see cref="Stream"/> (for deterministic host testing).
    /// </summary>
    /// <param name="generationId">Active generation identifier.</param>
    /// <param name="targetStream">Writable stream receiving the exact UTF-8 readiness line.</param>
    /// <param name="leaveOpen">Whether to leave <paramref name="targetStream"/> open after signaling/disposal.</param>
    /// <param name="logger">Optional diagnostic logger.</param>
    /// <exception cref="ArgumentException">The generation identifier is invalid or the stream is not writable.</exception>
    /// <exception cref="ArgumentNullException">The stream is null.</exception>
    public ReadinessSignaler(string generationId, Stream targetStream, bool leaveOpen = true, BoundedRingLogger? logger = null)
    {
        DefaultPolicyFactory.ValidateGenerationId(generationId);
        ArgumentNullException.ThrowIfNull(targetStream);
        if (!targetStream.CanWrite)
        {
            throw new ArgumentException("Readiness target stream must be writable.", nameof(targetStream));
        }

        _generationId = generationId;
        _targetStream = targetStream;
        _leaveStreamOpen = leaveOpen;
        _logger = logger;
    }

    /// <summary>Gets the active generation ID formatted into the readiness token.</summary>
    public string GenerationId => _generationId;

    /// <summary>Gets a value indicating whether readiness has already been signaled.</summary>
    public bool HasSignaled => Volatile.Read(ref _signaled) != 0;

    /// <summary>
    /// Parses <c>MELODY_READY_FD</c> from the process environment (returns <see langword="null"/> if absent or invalid).
    /// </summary>
    public static int? TryReadInheritedReadyFdFromEnvironment()
    {
        string? raw = Environment.GetEnvironmentVariable(ReadyFdEnvVar);
        if (!string.IsNullOrWhiteSpace(raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fd) &&
            fd >= 3)
        {
            return fd;
        }

        return null;
    }

    /// <summary>
    /// Reads <c>MELODY_GENERATION</c> from the process environment, returning <paramref name="fallback"/> if unset.
    /// </summary>
    public static string ReadGenerationIdFromEnvironment(string fallback = "gen-dev")
    {
        string? raw = Environment.GetEnvironmentVariable(GenerationEnvVar);
        return string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
    }

    /// <summary>
    /// Writes the exact generation-bound readiness line (<see cref="SupervisedProcess.FormatReadinessToken"/>)
    /// once. The pipe remains owned until teardown; PID 1 recognizes the complete newline-terminated token.
    /// </summary>
    /// <returns><see langword="true"/> if the readiness token was written cleanly (or no endpoint was configured in standalone mode); otherwise <see langword="false"/>.</returns>
    /// <exception cref="ObjectDisposedException">The signaler has been disposed.</exception>
    public bool SignalReady()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_closed != 0, this);
            if (_attempted)
            {
                return HasSignaled;
            }

            _attempted = true;
            bool succeeded = WriteToken();
            Volatile.Write(ref _signaled, succeeded ? 1 : 0);
            return succeeded;
        }
    }

    private bool WriteToken()
    {
        string token = SupervisedProcess.FormatReadinessToken(_generationId);
        byte[] utf8 = Encoding.UTF8.GetBytes(token);

        if (_targetStream is not null)
        {
            try
            {
                _targetStream.Write(utf8);
                _targetStream.Flush();
                _logger?.Info("readiness", $"Emitted readiness token for generation '{_generationId}' to stream.");
                return true;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _logger?.Error("readiness", $"Failed to emit readiness token to stream: {ex.Message}");
                return false;
            }
        }

        if (_linuxReadyFd is { } rawFd && LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            try
            {
                bool ok = WriteAllLinuxFd(rawFd, utf8);
                if (ok)
                {
                    _logger?.Info("readiness", $"Emitted readiness token for generation '{_generationId}' on fd={rawFd}.");
                }
                else
                {
                    _logger?.Error("readiness", $"Failed to emit complete readiness token on fd={rawFd}.");
                }

                return ok;
            }
            catch (Exception ex)
            {
                _logger?.Error("readiness", $"Exception emitting readiness token on fd={rawFd}: {ex.Message}");
                return false;
            }
        }

        if (_linuxReadyFd.HasValue)
        {
            return false; // An explicitly configured Linux endpoint is not standalone mode.
        }

        _logger?.Info("readiness", $"Readiness confirmed (standalone mode, generation='{_generationId}').");
        return true;
    }

    private static bool WriteAllLinuxFd(int rawFd, ReadOnlySpan<byte> data)
    {
        var fd = BorrowedFd.FromRaw(rawFd);
        int offset = 0;
        int retries = 0;

        while (offset < data.Length)
        {
            var res = LinuxIO.Write(fd, data.Slice(offset));
            if (res.IsSuccess)
            {
                if (res.Value <= 0)
                {
                    return false;
                }

                offset += res.Value;
                retries = 0;
                continue;
            }

            if (res.Error == LinuxError.Interrupted)
            {
                continue;
            }

            if (res.Error == LinuxError.TryAgain && retries++ < 50)
            {
                Thread.Sleep(5);
                continue;
            }

            return false;
        }

        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_closed != 0) return;
            _closed = 1;
            if (_linuxReadyFd is { } rawFd && LinuxRuntimeInfo.IsSupportedLinuxTarget)
            {
                _ = LinuxSyscall.CloseRaw(rawFd);
            }
            if (!_leaveStreamOpen)
            {
                _targetStream?.Dispose();
            }
        }
    }
}
