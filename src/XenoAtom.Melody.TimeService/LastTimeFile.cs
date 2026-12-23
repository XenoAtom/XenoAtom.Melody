// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;

namespace XenoAtom.Melody.TimeService;

/// <summary>The file <c>last-time</c>: a time that was right once. After a start with an empty battery, the clock can begin there.</summary>
internal sealed class LastTimeFile(string directory)
{
    internal const string Name = "last-time";

    // Longer than any time. The rest of a damaged file does not matter.
    private const int MaxLength = 64;

    private readonly string _path = Path.Combine(directory, Name);

    /// <summary>Reads the file.</summary>
    /// <returns>The time, or <see langword="null"/> if there is no file.</returns>
    /// <exception cref="InvalidDataException">The file does not contain a time.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be opened.</exception>
    internal DateTimeOffset? Read()
    {
        Span<byte> content = stackalloc byte[MaxLength];
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read);
            content = content[..file.ReadAtLeast(content, MaxLength, throwOnEndOfStream: false)];
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        return DateTimeOffset.TryParseExact(Encoding.UTF8.GetString(content).TrimEnd(), "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset time)
            ? time
            : throw new InvalidDataException("It does not contain a time.");
    }

    /// <summary>Writes the file. A crash leaves the old file or the new one, and never a part of it. It waits for the disk.</summary>
    /// <exception cref="IOException">The file cannot be written.</exception>
    /// <exception cref="UnauthorizedAccessException">The file cannot be written.</exception>
    internal void Write(DateTimeOffset time)
    {
        string temporary = _path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            file.Write(Encoding.UTF8.GetBytes(time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) + "\n"));
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, _path, overwrite: true);
    }
}
