// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Melody.Tool;

/// <summary>Reads a line at the terminal that the terminal does not show, for a password.</summary>
internal static class HiddenLine
{
    /// <summary>Asks a question, and reads until the Enter key.</summary>
    /// <param name="ask">Writes the question. The terminal does not show a key any more then, so whoever answers at once shows nothing.</param>
    /// <returns>The line.</returns>
    public static string Read(Action ask)
    {
        // .NET lets the terminal hide the keys from the first time that it looks for one until the end of the program.
        _ = Console.KeyAvailable;
        ask();
        return Read(static () => Console.ReadKey(intercept: true));
    }

    /// <summary>Reads until the Enter key.</summary>
    /// <param name="readKey">Waits for the next key.</param>
    /// <returns>The line. Backspace takes the last character away, and Ctrl+U all of them. No other key without a character counts.</returns>
    internal static string Read(Func<ConsoleKeyInfo> readKey)
    {
        var line = new StringBuilder();
        while (readKey() is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key == ConsoleKey.Backspace) line.Length -= line.Length == 0 ? 0 : line.Length > 1 && char.IsSurrogatePair(line[^2], line[^1]) ? 2 : 1;
            else if (key.KeyChar == '\u0015') line.Clear();
            else if (!char.IsControl(key.KeyChar)) line.Append(key.KeyChar);
        }
        return line.ToString();
    }
}
