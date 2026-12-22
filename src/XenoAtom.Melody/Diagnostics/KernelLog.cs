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

    /// <summary>The kernel refuses a record of more than 1024 bytes, and one write is one record.</summary>
    internal const int MaxRecordBytes = 900;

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
    /// <param name="source">The name of the process, at the start of each record.</param>
    /// <param name="path">The path of the device, or of an existing file for tests.</param>
    /// <returns>The log, or <see langword="null"/> if it is not available.</returns>
    /// <exception cref="ArgumentException"><paramref name="source"/> or <paramref name="path"/> is empty.</exception>
    public static KernelLog? TryOpen(string source, string path = DevicePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) return null;

        OpenHow how = OpenHow.Create(OpenFlags.WriteOnly | OpenFlags.CloExec);
        LinuxResult<OwnedFd> device = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
        return device.IsError ? null : new KernelLog(device.Value, source);
    }

    /// <summary>Writes a text, one record for each line. Errors are ignored: nothing could report them.</summary>
    /// <param name="level">The level of the text.</param>
    /// <param name="text">The text.</param>
    public void Write(LogLevel level, string text)
    {
        if (!_device.TryBorrow(out FdLease lease)) return;
        using (lease)
        {
            foreach (byte[] record in FormatRecords(level, _source, text))
            {
                while (LinuxIO.Write(lease.Fd, record).Error == LinuxError.Interrupted)
                {
                }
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
        foreach (string line in text.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            byte[] bytes = Encoding.UTF8.GetBytes(line.TrimEnd());
            for (int start = 0; start < bytes.Length;)
            {
                int end = Math.Min(bytes.Length, start + MaxRecordBytes - prefix.Length);
                // Do not cut a character.
                while (end < bytes.Length && (bytes[end] & 0xC0) == 0x80) end--;
                yield return [.. prefix, .. bytes.AsSpan(start, end - start), (byte)'\n'];
                start = end;
            }
        }
    }
}
