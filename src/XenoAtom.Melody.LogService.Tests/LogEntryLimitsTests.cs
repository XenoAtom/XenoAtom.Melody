// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.LogService.Tests;

[TestClass]
public sealed class LogEntryLimitsTests
{
    [TestMethod]
    [DataRow("a")]
    [DataRow("\"")]
    [DataRow("\u0001")]
    [DataRow("é")]
    [DataRow("😀")]
    [DataRow("a😀")]
    public void EachEntryFitsIntoAMessage(string part)
    {
        string text = string.Concat(Enumerable.Repeat(part, 100_000));
        foreach (string? exception in new[] { null, "short", text })
        {
            LogEntry entry = LogEntryLimits.Apply(new LogEntry(long.MaxValue, DateTimeOffset.MaxValue, TimeSpan.MinValue, LogLevel.Fatal, text, int.MinValue, text, int.MinValue, text, exception));
            // The default options of JSON need more space than those of the connection.
            Assert.IsLessThan(64 * 1024 - 500, JsonSerializer.SerializeToUtf8Bytes(entry, LogJson.Default.LogEntry).Length);
            StringAssert.EndsWith(entry.Text, $"... [cut, {text.Length} characters in all]");
            Assert.IsGreaterThan(4_000, entry.Text.Length);
            Assert.IsFalse(char.IsHighSurrogate(entry.Text[entry.Text.IndexOf("... [cut", StringComparison.Ordinal) - 1]));
            if (exception == text) StringAssert.EndsWith(entry.Exception, "characters in all]");
            else Assert.AreEqual(exception, entry.Exception);
        }
    }

    [TestMethod]
    public void AUsualEntryStaysAsItIs()
    {
        var entry = new LogEntry(1, DateTimeOffset.UnixEpoch, TimeSpan.Zero, LogLevel.Info, "sample.demo", 7, "demo", 0, new string('x', 30_000), new string('y', 20_000));
        Assert.AreEqual(entry, LogEntryLimits.Apply(entry));
    }
}
