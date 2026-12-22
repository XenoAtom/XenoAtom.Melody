// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Logging;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// Writes to the log of the kernel (<c>/dev/kmsg</c>), which survives the end of PID 1: the kernel saves it when it panics, and
/// <see cref="KernelCrashLog"/> reads it at the next boot.
/// </summary>
/// <remarks>It does not depend on XenoAtom.Logging, so that a fatal error can be written whatever the state of the process.</remarks>
public sealed class KernelLog : IDisposable
{
    /// <summary>Path of the device. The initramfs contains it, so PID 1 can use it before it mounts anything.</summary>
    public const string DevicePath = "/dev/kmsg";

    /// <summary>The name of PID 1 in the kernel log.</summary>
    public const string InitSource = "melody-init";

    /// <summary>The name of System in the kernel log. Its process id follows, because it can start several times in one boot.</summary>
    public const string SystemSource = "melody-system";

    /// <summary>The kernel refuses a record of more than 1024 bytes, and one write is one record.</summary>
    internal const int MaxRecordBytes = 900;

    // Keep the start of the failure and leave room for the panic in the last 10 KiB saved by pstore.
    private const int MaxMessageBytes = 5 * 1024;

    /// <summary>The start of the line of a fatal error, as the kernel saves it: facility 1 (user), level 2 (critical).</summary>
    internal const string FatalPrefix = "<10>";

    private readonly OwnedFd _device;
    private readonly byte[] _source;

    private KernelLog(OwnedFd device, string source)
    {
        _device = device;
        _source = Encoding.UTF8.GetBytes(source + ": ");
    }

    /// <summary>Opens the kernel log.</summary>
    /// <param name="source">The name of the process, at most 64 characters without control characters.</param>
    /// <param name="path">The path of the device, or of an existing file for tests.</param>
    /// <returns>The log, or <see langword="null"/> if it is not available.</returns>
    /// <exception cref="ArgumentException"><paramref name="source"/> or <paramref name="path"/> is empty.</exception>
    public static KernelLog? TryOpen(string source, string path = DevicePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || source.Length > 64 || source.Any(static c => SystemLog.CleanChar(c) != c)) return null;

        OpenHow how = OpenHow.Create(OpenFlags.WriteOnly | OpenFlags.CloExec | OpenFlags.NonBlocking);
        LinuxResult<OwnedFd> device = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
        return device.IsError ? null : new KernelLog(device.Value, source);
    }

    /// <summary>Writes up to 5 KiB, indenting continuations. Errors are ignored: nothing could report them.</summary>
    /// <param name="level">The level of the text.</param>
    /// <param name="text">The text.</param>
    public void Write(LogLevel level, string text)
    {
        if (!_device.TryBorrow(out FdLease lease)) return;
        using (lease)
        {
            foreach (byte[] record in FormatRecords(level, _source, text))
            {
                int retries = 3;
                LinuxResult<int> result;
                do result = LinuxIO.Write(lease.Fd, record);
                while (result.Error == LinuxError.Interrupted && retries-- > 0);
                if (result.IsError) return;
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => _device.Dispose();

    internal static IEnumerable<byte[]> FormatRecords(LogLevel level, byte[] source, string text)
    {
        // The levels of the kernel: 2 critical, 3 error, 4 warning, 6 information, 7 debug.
        int priority = level switch
        {
            >= LogLevel.Fatal => 2,
            LogLevel.Error => 3,
            LogLevel.Warn => 4,
            LogLevel.Info => 6,
            _ => 7,
        };
        byte[] prefix = [(byte)'<', .. Encoding.UTF8.GetBytes((8 + priority).ToString(System.Globalization.CultureInfo.InvariantCulture)), (byte)'>', .. source];
        int remaining = MaxMessageBytes;
        string clean = SystemLog.CleanLines(text[..Math.Min(text.Length, MaxMessageBytes)]);
        foreach (string line in clean.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            byte[] bytes = Encoding.UTF8.GetBytes(line.TrimEnd());
            for (int start = 0; start < bytes.Length;)
            {
                int capacity = Math.Min(MaxRecordBytes, remaining - 1) - prefix.Length;
                if (capacity < 4) yield break; // Always room for at least one UTF-8 scalar.
                int end = Math.Min(bytes.Length, start + capacity);
                // Do not cut a character.
                while (end < bytes.Length && (bytes[end] & 0xC0) == 0x80) end--;
                byte[] record = [.. prefix, .. bytes.AsSpan(start, end - start), (byte)'\n'];
                yield return record;
                if (remaining == MaxMessageBytes) prefix = [.. prefix, .. "    "u8];
                remaining -= record.Length;
                start = end;
            }
        }
    }
}
