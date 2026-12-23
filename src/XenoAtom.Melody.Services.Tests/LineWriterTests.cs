// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services.Hosting;

namespace XenoAtom.Melody.Services.Tests;

[TestClass]
public sealed class LineWriterTests
{
    [TestMethod]
    public void EachLine_IsAMessage()
    {
        var lines = new List<string>();
        using var writer = new LineWriter(lines.Add);
        writer.WriteLine("one");
        writer.Write("two and ");
        writer.Write('3');
        Assert.HasCount(1, lines);
        writer.Write("\r\n\nfour\nfive".ToCharArray(), 0, 10);
        CollectionAssert.AreEqual(new[] { "one", "two and 3", "four" }, lines);
        writer.Flush();
        writer.Flush();
        CollectionAssert.AreEqual(new[] { "one", "two and 3", "four", "fi" }, lines);
    }

    [TestMethod]
    public void ALineWithoutAnEnd_ComesInParts()
    {
        var lengths = new List<int>();
        using var writer = new LineWriter(line => lengths.Add(line.Length));
        writer.Write(new string('a', 2 * LineWriter.MaxLength + 5));
        writer.Write(new string('b', LineWriter.MaxLength - 5));
        writer.WriteLine();
        CollectionAssert.AreEqual(new[] { LineWriter.MaxLength, LineWriter.MaxLength, LineWriter.MaxLength }, lengths);
    }
}
