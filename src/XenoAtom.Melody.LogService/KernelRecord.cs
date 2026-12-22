// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Text;
using System.Text;
using XenoAtom.Logging;

namespace XenoAtom.Melody.LogService;

/// <summary>A message of the kernel, as <c>/dev/kmsg</c> gives it.</summary>
internal readonly record struct KernelRecord(long Sequence, LogLevel Level, TimeSpan Time, string Text)
{
    /// <summary>
    /// Parses <c>priority,sequence,microseconds,flags[,...];text</c>. Lines after the first describe the device and are left out.
    /// </summary>
    /// <returns><see langword="false"/> for a record that is not of the kernel itself, such as those of PID 1, or is not valid.</returns>
    internal static bool TryParse(ReadOnlySpan<byte> data, out KernelRecord record)
    {
        record = default;
        int separator = data.IndexOf((byte)';');
        if (separator < 0) return false;
        ReadOnlySpan<byte> prefix = data[..separator];
        if (!TryReadNumber(ref prefix, out long priority) || !TryReadNumber(ref prefix, out long sequence) || !TryReadNumber(ref prefix, out long microseconds)) return false;
        // The facility is above the 3 bits of the level. 0 is the kernel.
        if (priority is < 0 or > 7 || sequence < 0 || microseconds is < 0 or > long.MaxValue / TimeSpan.TicksPerMicrosecond) return false;

        ReadOnlySpan<byte> text = data[(separator + 1)..];
        int end = text.IndexOf((byte)'\n');
        if (end >= 0) text = text[..end];
        LogLevel level = priority switch
        {
            <= 2 => LogLevel.Fatal,
            3 => LogLevel.Error,
            4 => LogLevel.Warn,
            <= 6 => LogLevel.Info,
            _ => LogLevel.Debug,
        };
        record = new KernelRecord(sequence, level, TimeSpan.FromMicroseconds(microseconds), Encoding.UTF8.GetString(text));
        return true;
    }

    private static bool TryReadNumber(ref ReadOnlySpan<byte> data, out long value)
    {
        if (!Utf8Parser.TryParse(data, out value, out int length)) return false;
        data = length < data.Length && data[length] == (byte)',' ? data[(length + 1)..] : [];
        return true;
    }
}
