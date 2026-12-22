// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.Tests;

/// <summary>A message that a test reads.</summary>
internal readonly record struct TestLogEntry(LogLevel Level, string Category, int EventId, string Message);

/// <summary>
/// Collects the messages of one test. Logging is global to the process, and the tests of an assembly run one after the other.
/// </summary>
internal sealed class TestLog : IDisposable
{
    public TestLog(TextWriter? console = null, KernelLog? kernelLog = null)
    {
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        Assert.IsTrue(SystemLog.Start(console ?? TextWriter.Null, kernelLog));
    }

    public IReadOnlyList<TestLogEntry> Entries
    {
        get
        {
            var entries = new List<TestLogEntry>();
            ReadOnlySpan<byte> records = SystemLog.GetRecentRecords();
            for (; LogRecord.Read(records, out LogRecord record, out int size) == OperationStatus.Done; records = records[size..])
                entries.Add(new TestLogEntry(record.Level, Encoding.UTF8.GetString(record.LoggerName), record.EventId, Encoding.UTF8.GetString(record.Text)));
            return entries;
        }
    }

    public void Dispose() => SystemLog.Stop(TimeSpan.FromSeconds(5));
}
