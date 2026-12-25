// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Gives each line that a command shows, as soon as it is there.
/// </summary>
/// <param name="onLine">Gets the line.</param>
internal sealed class LineWriter(Action<string> onLine) : TextWriter
{
    public override Encoding Encoding => Encoding.UTF8;

    public override void WriteLine(string? line) => onLine(line ?? "");
}
