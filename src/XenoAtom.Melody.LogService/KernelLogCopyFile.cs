// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.LogService;

/// <summary>A copy of the kernel log of one boot, which PID 1 made.</summary>
internal sealed class KernelLogCopyFile
{
    // 2 MiB of the kernel log can take a few times more here, because each unusual byte takes four.
    private const long MaxBytes = 16 * 1024 * 1024;
    private const int MaxHeaderBytes = 512;
    private const int RecordsPerBatch = 2000;

    private readonly string _path;

    private KernelLogCopyFile(string path, KernelLogCopyHeader header)
    {
        _path = path;
        Header = header;
    }

    internal KernelLogCopyHeader Header { get; }

    /// <summary>Gets whether the kernel overwrote records before PID 1 copied them. <see cref="Read"/> sets it before its first result.</summary>
    internal bool HasGap { get; private set; }

    /// <summary>Gets the copies in a directory, the oldest boot first. Files that are not valid are left out.</summary>
    /// <param name="directory">The directory. It may be missing.</param>
    /// <param name="onError">Gets why a file is left out.</param>
    internal static List<KernelLogCopyFile> List(string directory, Action<string> onError)
    {
        var copies = new List<KernelLogCopyFile>();
        try
        {
            if (!Directory.Exists(directory)) return copies;
            foreach (string path in Directory.EnumerateFiles(directory, "*" + KernelLogCopyHeader.Extension))
            {
                try
                {
                    if (TryReadHeader(path, out KernelLogCopyHeader header)) copies.Add(new KernelLogCopyFile(path, header));
                    else onError($"{path} is not a copy of the kernel log.");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    onError(ex.Message);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onError(ex.Message);
        }

        copies.Sort(static (left, right) => left.Header.StartedMs.CompareTo(right.Header.StartedMs));
        return copies;
    }

    /// <summary>Reads the messages after a number, in batches that can each be stored alone.</summary>
    /// <param name="after">The number up to which the messages are known.</param>
    /// <returns>Messages, and the number up to which they are complete. The last batch has the number of the whole copy, and may be empty.</returns>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be read.</exception>
    internal IEnumerable<(IReadOnlyList<KernelMessage> Messages, long Sequence)> Read(long after)
    {
        byte[] data = File.ReadAllBytes(_path);
        var reader = new KernelLogReader();
        long time = 0;
        int count = 0;
        bool isFirst = true;
        for (int start = data.AsSpan().IndexOf((byte)'\n') + 1; start < data.Length;)
        {
            int length = data.AsSpan(start).IndexOf((byte)'\n');
            // The end of a file that was cut.
            if (length < 0) break;
            // The other lines describe the device of the record before.
            if (data[start] != (byte)' ' && KernelRecord.TryParse(data.AsSpan(start, length), out KernelRecord record) && record.Sequence > after)
            {
                if (isFirst) HasGap = record.Sequence > after + 1;
                isFirst = false;
                // Nobody waits for the next line here. The time of the records tells which ones belong together.
                time = Math.Max(time, (long)record.Time.TotalMilliseconds);
                reader.Add(in record, time);
                count++;
            }

            start += length + 1;
            if (count < RecordsPerBatch) continue;
            count = 0;
            IReadOnlyList<KernelMessage> messages = reader.Take(time, all: false, out long sequence);
            if (messages.Count > 0) yield return (messages, sequence);
        }

        // A copy that was cut has less than it says. Nobody can read more of it later.
        yield return (reader.Take(time, all: true, out long last), Math.Max(last, Header.LastSequence));
    }

    private static bool TryReadHeader(string path, out KernelLogCopyHeader header)
    {
        header = default;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0);
        if (stream.Length > MaxBytes) return false;
        Span<byte> buffer = stackalloc byte[MaxHeaderBytes];
        buffer = buffer[..stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)];
        int end = buffer.IndexOf((byte)'\n');
        return end > 0 && KernelLogCopyHeader.TryParse(Encoding.UTF8.GetString(buffer[..end]), out header) &&
               Path.GetFileNameWithoutExtension(path) == header.BootId;
    }
}
