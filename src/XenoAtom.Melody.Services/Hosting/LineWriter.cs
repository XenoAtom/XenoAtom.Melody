// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Melody.Services.Hosting;

/// <summary>Gives each line that a program writes to somebody else. The console of a machine shows no app, so what an app writes there goes to the log.</summary>
/// <param name="onLine">Gets each line that is not empty. <see cref="Console"/> lets only one thread write at a time.</param>
internal sealed class LineWriter(Action<string> onLine) : TextWriter
{
    /// <summary>A longer line comes in parts, so a program that never ends its line takes no more memory than that.</summary>
    internal const int MaxLength = 4096;

    private readonly StringBuilder _line = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value) => Write([value]);

    public override void Write(string? value) => Write(value.AsSpan());

    public override void Write(char[] buffer, int index, int count) => Write(buffer.AsSpan(index, count));

    public override void Write(ReadOnlySpan<char> text)
    {
        while (!text.IsEmpty)
        {
            int length = Math.Min(MaxLength - _line.Length, text.Length), end = text[..length].IndexOf('\n');
            _line.Append(text[..(end < 0 ? length : end)]);
            text = text[(end < 0 ? length : end + 1)..];
            if (end >= 0 || _line.Length == MaxLength) Flush();
        }
    }

    /// <summary>Gives the line that has not ended yet.</summary>
    public override void Flush()
    {
        string line = _line.ToString().TrimEnd('\r');
        _line.Clear();
        if (line.Length > 0) onLine(line);
    }
}
