// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// Writes to the log of the kernel (<c>/dev/kmsg</c>) and reads it. It survives the end of PID 1: the kernel saves it when it panics, and the
/// crash service makes a report of it at the next boot.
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

    // Whoever reads a record gets at most 2 KiB of it, with the numbers before the text and each byte that is not printable ASCII as "\xNN". The kernel leaves out the rest without a sign.
    private const int MaxReadableBytes = 1900;

    // For such a record, and the lines that describe the device.
    private const int MaxReadBytes = 16 * 1024;

    // 2 MiB hold at most 64 Ki records. A driver that writes all the time must not keep PID 1 here.
    private const int MaxReadRecords = 128 * 1024;

    // Keep the start of the failure and leave room for the panic in the last 10 KiB saved by pstore.
    private const int MaxMessageBytes = 5 * 1024;

    /// <summary>The start of the line of a fatal error, as the kernel saves it: facility 1 (user), level 2 (critical).</summary>
    internal const string FatalPrefix = "<10>";

    // No write waits, so this is only for a thread that never comes back: a fatal error must still be written.
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(1);

    // Keeps the lines of a message together.
    private readonly Lock _lock = new();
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

        return OpenWriter(path).TryGetValue(out OwnedFd? device) ? new KernelLog(device, source) : null;
    }

    /// <summary>Opens the kernel log only for writing: each write is a record of its own.</summary>
    internal static LinuxResult<OwnedFd> OpenWriter(string path = DevicePath)
    {
        OpenHow how = OpenHow.Create(OpenFlags.WriteOnly | OpenFlags.CloExec | OpenFlags.NonBlocking);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
    }

    /// <summary>Opens the kernel log for reading, from the oldest record that the kernel still has.</summary>
    /// <exception cref="LinuxException">The kernel log is not available.</exception>
    internal static OwnedFd OpenReader()
    {
        OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec | OpenFlags.NonBlocking);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(DevicePath), in how).ThrowIfError($"open {DevicePath}");
    }

    /// <summary>Reads the records after the last one that it read, without waiting for more.</summary>
    /// <param name="device">The descriptor from <see cref="OpenReader"/>.</param>
    /// <param name="onRecord">Gets each record as the kernel gives it.</param>
    /// <exception cref="LinuxException">The kernel log cannot be read.</exception>
    internal static void Read(BorrowedFd device, Action<ReadOnlySpan<byte>> onRecord)
    {
        byte[] buffer = new byte[MaxReadBytes];
        for (int i = 0; i < MaxReadRecords; i++)
        {
            LinuxResult<int> result = LinuxIO.Read(device, buffer);
            if (result.IsError)
            {
                if (result.Error == LinuxError.TryAgain) return;
                // BrokenPipe: the kernel overwrote the next record. The read after it continues with the oldest one.
                if (result.Error == LinuxError.Interrupted || result.Error == LinuxError.BrokenPipe) continue;
                result.ThrowIfError("read the kernel log");
            }

            if (result.Value == 0) return;
            onRecord(buffer.AsSpan(0, result.Value));
        }
    }

    /// <summary>Has <see cref="Read"/> start again from the oldest record that the kernel still has.</summary>
    /// <param name="device">The descriptor from <see cref="OpenReader"/>.</param>
    /// <exception cref="LinuxException">The kernel log cannot be read.</exception>
    internal static void Rewind(BorrowedFd device) => LinuxIO.LSeek(device, 0, SeekWhence.Set).ThrowIfError("rewind the kernel log");

    /// <summary>Formats the latest messages of this boot: those of the kernel, PID 1 and System.</summary>
    /// <param name="device">The descriptor from <see cref="OpenReader"/>.</param>
    /// <param name="maxCount">The maximum number of messages.</param>
    /// <param name="warningsOnly">Leaves out the messages below a warning.</param>
    /// <exception cref="LinuxException">The kernel log cannot be read.</exception>
    internal static string FormatLatest(BorrowedFd device, int maxCount, bool warningsOnly)
    {
        var latest = new Queue<KernelMessage>(maxCount);
        var reader = new KernelLogReader();
        Read(device, data =>
        {
            if (!KernelRecord.TryParse(data, out KernelRecord record)) return;
            long time = (long)record.Time.TotalMilliseconds;
            reader.Add(in record, time);
            Keep(reader.Take(time, all: false, out _));
        });
        Keep(reader.Take(0, all: true, out _));
        return latest.Count == 0 ? "(no logs)" : string.Join('\n', latest.Select(static message => message.Format()));

        void Keep(IReadOnlyList<KernelMessage> messages)
        {
            foreach (KernelMessage message in messages)
            {
                if (warningsOnly && message.Level < LogLevel.Warn) continue;
                if (latest.Count == maxCount) latest.Dequeue();
                latest.Enqueue(message);
            }
        }
    }

    /// <summary>Writes up to 5 KiB, indenting continuations. Errors are ignored: nothing could report them.</summary>
    /// <param name="level">The level of the text.</param>
    /// <param name="text">The text.</param>
    public void Write(LogLevel level, string text)
    {
        if (!_device.TryBorrow(out FdLease lease)) return;
        bool isLocked = _lock.TryEnter(LockTimeout);
        try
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
        finally
        {
            if (isLocked) _lock.Exit();
            lease.Dispose();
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
                int readable = MaxReadableBytes - prefix.Sum(GetReadableLength);
                if (capacity < 4 || readable < 4 * 4) yield break; // Always room for at least one UTF-8 scalar.
                int end = start;
                while (end < bytes.Length && end - start < capacity && (readable -= GetReadableLength(bytes[end])) >= 0) end++;
                // Do not cut a character.
                while (end < bytes.Length && (bytes[end] & 0xC0) == 0x80) end--;
                byte[] record = [.. prefix, .. bytes.AsSpan(start, end - start), (byte)'\n'];
                yield return record;
                if (remaining == MaxMessageBytes) prefix = [.. prefix, .. "    "u8];
                remaining -= record.Length;
                start = end;
            }
        }

        static int GetReadableLength(byte value) => value is < 0x20 or >= 0x7f or (byte)'\\' ? 4 : 1;
    }
}
