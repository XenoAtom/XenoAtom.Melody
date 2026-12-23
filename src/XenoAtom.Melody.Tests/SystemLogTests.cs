// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class SystemLogTests
{
    private static readonly Logger Log = LogManager.GetLogger("boot");

    [TestMethod]
    public void MessagesAreOnTheConsoleAndInMemory()
    {
        using var console = new StringWriter { NewLine = "\n" };
        using var logs = new TestLog(console);
        for (int i = 1; i <= 5; i++) Log.Info($"line-{i}");

        StringAssert.Matches(console.ToString(), new(@"^\[ *\d+ms\] \[INF\] \[boot\] line-1\n"));
        Assert.AreEqual("line-5", logs.Entries[^1].Message);
        string recent = SystemLog.FormatRecent(2);
        Assert.IsTrue(console.ToString().EndsWith(recent + "\n", StringComparison.Ordinal));
        Assert.AreEqual(2, recent.Split('\n').Length);
    }

    [TestMethod]
    public void MessagesStayAvailableAfterTheEnd()
    {
        using var logs = new TestLog();
        Log.Error("the last one");
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        Log.Info("ignored");
        StringAssert.EndsWith(SystemLog.FormatRecent(), "[ERR] [boot] the last one");
    }

    [TestMethod]
    public void ALineCannotPassForAnother()
    {
        using var console = new StringWriter { NewLine = "\n" };
        using var logs = new TestLog(console);
        Log.Error(new InvalidOperationException("first\n[   1ms] [INF] [boot] forged"), $"a\u001bb\n[   1ms] [INF] [boot] forged{new string('x', 5000)}");

        string[] lines = console.ToString().TrimEnd('\n').Split('\n');
        StringAssert.Contains(lines[0], "[ERR] [boot] a b [   1ms]");
        Assert.IsLessThan(1100, lines[0].Length);
        Assert.IsTrue(lines.Skip(1).All(static line => line.StartsWith("    ", StringComparison.Ordinal)));
        Assert.IsFalse(lines.Any(static line => line.Any(char.IsControl)));
        StringAssert.Contains(console.ToString(), "System.InvalidOperationException: first");
    }

    [TestMethod]
    public void ALineOfTheLogServiceCannotPassForAnother()
    {
        string line = SystemLog.Format(1, LogLevel.Info, "other", "name\n[melody.init]", eventId: null, "forged\n[melody.init]", exception: null);
        Assert.IsFalse(line.Contains('\n'));
    }

    [TestMethod]
    public void AWriterCanComeLater()
    {
        Assert.IsFalse(SystemLog.AddWriter(new CountingWriter()));
        using var log = new TestLog();
        LogManager.GetLogger("test").Info("before");
        var writer = new CountingWriter();
        Assert.IsTrue(SystemLog.AddWriter(writer));
        LogManager.GetLogger("test").Info("after");
        Assert.AreEqual(1, writer.Count);
    }

    private sealed class CountingWriter : LogWriter
    {
        internal int Count { get; private set; }

        protected override void Log(LogMessage logMessage) => Count++;
    }

    [TestMethod]
    public void CategoryAndUnicodeSeparatorsCannotStartAnotherLine()
    {
        using var console = new StringWriter { NewLine = "\n" };
        using var logs = new TestLog(console);
        Logger logger = LogManager.GetLogger("name\n\u001b" + new string('x', 100));
        logger.Info("first\u2028[boot] second\u2029third");
        string recent = SystemLog.FormatRecent();
        StringAssert.EndsWith(recent, $"[name  {new string('x', 58)}] first [boot] second third");
        Assert.AreEqual(recent + "\n", console.ToString());
    }

    [TestMethod]
    public void StepsSurviveFormatting()
    {
        using var logs = new TestLog();
        Log.Info(new LogEventId(4, "Boot.DevicesReady"), "ready");
        StringAssert.EndsWith(SystemLog.FormatRecent(), "[boot] #4 ready");
    }

    [TestMethod]
    public void TheLevelCanChangeWhileMessagesAreWritten()
    {
        using var logs = new TestLog();
        Logger other = LogManager.GetLogger("other");
        SystemLog.SetLevel("", LogLevel.Error);
        SystemLog.SetLevel("boot", LogLevel.Trace);
        Log.Trace("seen");
        other.Warn("not seen");
        SystemLog.SetLevel("", LogLevel.Warn);
        other.Warn("seen too");
        CollectionAssert.AreEqual(new[] { "seen", "seen too" }, logs.Entries.Select(static entry => entry.Message).ToArray());

        SystemLog.Stop(TimeSpan.FromSeconds(5));
        SystemLog.SetLevel("", LogLevel.Info);
    }

    [TestMethod]
    public void AFailingConsoleDoesNotReachTheCaller()
    {
        var console = new StringWriter();
        using var logs = new TestLog(console);
        console.Dispose();
        Log.Info("kept in memory");
        Assert.AreEqual("kept in memory", logs.Entries[^1].Message);
    }

    [TestMethod]
    public void ASecondStartIsReportedAndDoesNotThrow()
    {
        using var logs = new TestLog();
        using var console = new StringWriter();
        Assert.IsFalse(SystemLog.Start(console));
        StringAssert.Contains(console.ToString(), "Logging cannot start");
        Log.Info("still there");
        Assert.AreEqual("still there", logs.Entries[^1].Message);
    }

    [TestMethod]
    public void AFailingFallbackConsoleDoesNotEscapeStartup()
    {
        using var logs = new TestLog();
        using var console = new FailingWriter();
        Assert.IsFalse(SystemLog.Start(console));
    }

    private sealed class FailingWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new InvalidOperationException();
    }

    [TestMethod]
    public void KernelRecordsHaveALevelAndABoundedSize()
    {
        byte[] source = "melody-init: "u8.ToArray();
        CollectionAssert.AreEqual(
            new[] { "<10>melody-init: Unhandled exception: X\n", "<10>melody-init:        at Y\n" },
            KernelLog.FormatRecords(LogLevel.Fatal, source, "Unhandled exception: X\r\n\n   at Y\n").Select(Encoding.UTF8.GetString).ToArray());

        string text = "a" + string.Concat(Enumerable.Repeat("é", 2000));
        byte[][] records = KernelLog.FormatRecords(LogLevel.Info, source, text).ToArray();
        Assert.IsTrue(records.All(static r => r.Length <= KernelLog.MaxRecordBytes + 1 && r[^1] == '\n'));
        Assert.AreEqual(text, string.Concat(records.Select(static (r, i) => Encoding.UTF8.GetString(r)[("<14>melody-init: ".Length + (i == 0 ? 0 : 4))..^1])));
    }

    [TestMethod]
    public void KernelRecordsAlwaysMakeProgressAndLeaveRoomForThePanic()
    {
        byte[] source = "melody-init: "u8.ToArray();
        byte[] tooLong = new byte[KernelLog.MaxRecordBytes - 4];
        Assert.IsEmpty(KernelLog.FormatRecords(LogLevel.Info, tooLong, "x").Take(2).ToArray());
        foreach (string text in new[] { new string('x', 100_000), string.Concat(Enumerable.Repeat("x\n", 10_000)) })
        {
            byte[][] records = KernelLog.FormatRecords(LogLevel.Fatal, source, "Unhandled exception: " + text).ToArray();
            StringAssert.StartsWith(Encoding.UTF8.GetString(records[0]), "<10>melody-init: Unhandled exception: ");
            Assert.IsLessThanOrEqualTo(5 * 1024, records.Sum(static r => r.Length));
        }
    }

    [TestMethod]
    public void DirectAndSplitKernelMessagesCannotStartFreshLogLines()
    {
        byte[] source = "melody-init: "u8.ToArray();
        string text = "bad\u0000\r\u001b\u2028\u2029text\n[bootstrap] forged" + new string('x', 1800);
        string[] lines = KernelLog.FormatRecords(LogLevel.Fatal, source, text).Select(Encoding.UTF8.GetString).ToArray();
        Assert.AreEqual("<10>melody-init: bad     text\n", lines[0]);
        Assert.IsTrue(lines.Skip(1).All(static line => line.StartsWith("<10>melody-init:     ", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void TheKernelLogGetsTheMessagesFromInfo()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Linux only.");
        string path = Path.GetTempFileName();
        try
        {
            using (KernelLog kernelLog = KernelLog.TryOpen("melody-init", path)!)
            using (new TestLog(kernelLog: kernelLog))
            {
                Log.Debug("not for the kernel");
                Log.Warn("for the kernel");
                Log.Info(new LogEventId(4, "Boot.DevicesReady"), "ready");
            }

            Assert.AreEqual("<12>melody-init: [boot] for the kernel\n<14>melody-init: [boot] #4 ready\n", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // Each line is a write of its own, and only its place tells which message it belongs to.
    [TestMethod]
    public void TheLinesOfAMessageStayTogetherInTheKernelLog()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Linux only.");
        const int Threads = 4, Messages = 500;
        string path = Path.GetTempFileName();
        try
        {
            using (KernelLog kernelLog = KernelLog.TryOpen("melody-system[7]", path)!)
            {
                Thread[] threads = [.. Enumerable.Range(0, Threads).Select(id => new Thread(() =>
                {
                    for (int i = 0; i < Messages; i++) kernelLog.Write(LogLevel.Error, $"{id}\n{id}\n{id}");
                }))];
                foreach (Thread thread in threads) thread.Start();
                foreach (Thread thread in threads) thread.Join();
            }

            string[] lines = File.ReadAllLines(path);
            Assert.HasCount(3 * Threads * Messages, lines);
            foreach (string[] message in lines.Chunk(3))
            {
                string id = message[0][^1..];
                CollectionAssert.AreEqual(new[] { $"<11>melody-system[7]: {id}", $"<11>melody-system[7]:     {id}", $"<11>melody-system[7]:     {id}" }, message);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
