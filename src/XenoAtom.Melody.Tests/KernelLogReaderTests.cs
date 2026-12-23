// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class KernelLogReaderTests
{
    private const long Now = 1_000_000;

    private readonly KernelLogReader _reader = new();

    [TestMethod]
    [DataRow("6,339,5140900,-;NET: Registered protocol family 10\n SUBSYSTEM=net\n", 0, LogLevel.Info, 339, 5140900, "NET: Registered protocol family 10")]
    [DataRow("4,1,7,c,caller=T1;a;b", 0, LogLevel.Warn, 1, 7, "a;b")]
    [DataRow("0,1,7,-;", 0, LogLevel.Fatal, 1, 7, "")]
    [DataRow("14,339,5140900,-;melody-init: from PID 1\n", 1, LogLevel.Info, 339, 5140900, "melody-init: from PID 1")]
    [DataRow("191,1,7,-;the highest facility", 23, LogLevel.Debug, 1, 7, "the highest facility")]
    public void ARecordIsParsed(string data, int facility, LogLevel level, long sequence, long microseconds, string text)
    {
        Assert.IsTrue(KernelRecord.TryParse(Encoding.UTF8.GetBytes(data), out KernelRecord record));
        Assert.AreEqual(new KernelRecord(sequence, facility, level, TimeSpan.FromMicroseconds(microseconds), text), record);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("6")]
    [DataRow("6;no time")]
    [DataRow("-1,1,1,-;text")]
    [DataRow("x,1,1,-;text")]
    [DataRow("6,-1,1,-;text")]
    [DataRow("6,2,9223372036854775807,-;text")]
    [DataRow("4294967296,2,1,-;text")]
    public void ARecordThatIsNotValidIsRefused(string data) => Assert.IsFalse(KernelRecord.TryParse(Encoding.UTF8.GetBytes(data), out _));

    [TestMethod]
    [DataRow(@"caf\xc3\xa9", "café")]
    [DataRow(@"C:\x5cx41", @"C:\x41")]
    [DataRow(@"a\x1b[0m", "a\u001b[0m")]
    [DataRow(@"\x5c", @"\")]
    [DataRow(@"cut \xc", @"cut \xc")]
    [DataRow(@"cut \x", @"cut \x")]
    [DataRow(@"cut \", @"cut \")]
    [DataRow(@"not hexadecimal \xzz \n", @"not hexadecimal \xzz \n")]
    [DataRow(@"not valid \xc3", "not valid \uFFFD")]
    public void EscapedBytesAreDecoded(string text, string expected)
    {
        Assert.IsTrue(KernelRecord.TryParse(Encoding.UTF8.GetBytes("6,1,1,-;" + text + "\n"), out KernelRecord record));
        Assert.AreEqual(expected, record.Text);
    }

    [TestMethod]
    public void AMessageKeepsItsParts()
    {
        Add("14,1,2000,-;melody-init: [boot] #7 Launching generation 'dev'.");
        Add("12,2,3000,-;melody-system[604]: [input] No keyboard was found.");
        Add("10,3,4000,-;melody-init: Unhandled exception: bad");
        Add("4,4,5000,-;a kernel [message] #1");

        CollectionAssert.AreEqual(
            new[]
            {
                "[       2ms] [INF] [melody.init] [boot] #7 Launching generation 'dev'.",
                "[       3ms] [WRN] [melody.system] [input] No keyboard was found.",
                "[       4ms] [FTL] [melody.init] Unhandled exception: bad",
                "[       5ms] [WRN] [kernel] a kernel [message] #1",
            },
            Take(all: true, expectedSequence: 4));
    }

    [TestMethod]
    [DataRow("[boot]", "boot", null, "")]
    [DataRow("[boot] #7", "boot", 7, "")]
    [DataRow("[boot] #-7 text", "boot", -7, "text")]
    [DataRow("[boot] #seven text", "boot", null, "#seven text")]
    [DataRow("[boot text", "", null, "[boot text")]
    [DataRow("[1]: not a logger", "", null, "[1]: not a logger")]
    [DataRow("", "", null, "")]
    public void AnUnusualMessageIsKept(string line, string logger, int? eventId, string text)
    {
        Add("14,1,1,-;melody-init: " + line);
        KernelMessage message = _reader.Take(Now, all: true, out _).Single();
        Assert.AreEqual((logger, eventId, text), (message.Logger, message.EventId, message.Text));
        Assert.AreEqual((KernelMessage.InitComponent, 1), (message.Component, message.ProcessId));
    }

    [TestMethod]
    [DataRow("14,1,1,-;systemd[1]: another process")]
    [DataRow("14,1,1,-;no name")]
    [DataRow("14,1,1,-;melody-system: no process id")]
    [DataRow("14,1,1,-;melody-system[]: no process id")]
    [DataRow("14,1,1,-;melody-system[x]: no process id")]
    [DataRow("14,1,1,-;melody-systemd[4]: another name")]
    [DataRow("7,1,1,-;a debug message of the kernel")]
    public void OtherRecordsAreLeftOut(string data)
    {
        Add(data);
        Assert.IsEmpty(_reader.Take(Now, all: true, out long sequence));
        Assert.AreEqual(1, sequence);
    }

    [TestMethod]
    public void TheLinesOfTwoProcessesAndTheKernelAreJoined()
    {
        Add("11,1,1000,-;melody-system[604]: [display] The display cannot start.");
        Add("6,2,1000,-;usb 1-1: new device\n SUBSYSTEM=usb");
        Add("12,3,1000,-;melody-init: [boot] first");
        Add(@"11,4,1000,-;melody-system[604]:     System.IO.IOException: d\xc3\xa9faut");
        Add("12,5,1000,-;melody-init:     more");
        Add("6,6,1000,-;usb 1-1: ready");
        Add("11,7,1000,-;melody-system[604]:        at Start()");
        // Another System has another number.
        Add("14,8,1000,-;melody-system[700]: [boot] again");

        CollectionAssert.AreEqual(
            new[]
            {
                "[       1ms] [ERR] [melody.system] [display] The display cannot start.\n    System.IO.IOException: défaut\n       at Start()",
                "[       1ms] [INF] [kernel] usb 1-1: new device",
                "[       1ms] [WRN] [melody.init] [boot] first\n    more",
                "[       1ms] [INF] [kernel] usb 1-1: ready",
                "[       1ms] [INF] [melody.system] [boot] again",
            },
            Take(all: true, expectedSequence: 8));
    }

    [TestMethod]
    public void AMessageThatTheWriterCutIntoRecordsIsOneMessage()
    {
        string text = "[boot] #3 " + string.Concat(Enumerable.Repeat("é\\", 700));
        byte[][] records = KernelLog.FormatRecords(LogLevel.Error, "melody-init: "u8.ToArray(), text + "\n   at X()\n").ToArray();
        Assert.HasCount(6, records);
        for (int i = 0; i < records.Length; i++) Add(Encoding.ASCII.GetString(Escape(records[i], i)));

        KernelMessage message = _reader.Take(Now, all: true, out _).Single();
        string[] lines = message.Exception!.Split('\n');
        Assert.AreEqual(text, "[boot] #3 " + message.Text + string.Concat(lines[..^1]));
        Assert.AreEqual("   at X()", lines[^1]);
        Assert.AreEqual((0L, 5L, LogLevel.Error, 3), (message.FirstSequence, message.LastSequence, message.Level, message.EventId!.Value));

        // As /dev/kmsg does for "<11>text\n".
        static byte[] Escape(byte[] record, int sequence)
        {
            var escaped = new StringBuilder($"11,{sequence},1,-;");
            foreach (byte value in record.AsSpan(4..^1)) escaped.Append(value is < 0x20 or > 0x7e or (byte)'\\' ? $"\\x{value:x2}" : (char)value);
            return Encoding.ASCII.GetBytes(escaped.Append('\n').ToString());
        }
    }

    [TestMethod]
    [DataRow("é", 2000)]
    [DataRow("\\", 4000)]
    [DataRow("x", 4000)]
    public void TheKernelGivesBackAllThatWasWritten(string part, int count)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MELODY_TEST_CGROUP_ROOT")) || LinuxProcess.GetEuid() != 0)
            Assert.Inconclusive("Set MELODY_TEST_CGROUP_ROOT in an isolated Linux test VM running as root.");

        string source = $"test-{Guid.NewGuid():N}", text = string.Concat(Enumerable.Repeat(part, count));
        using OwnedFd device = KernelLog.OpenReader();
        using (KernelLog log = KernelLog.TryOpen(source)!) log.Write(LogLevel.Info, text);

        var read = new StringBuilder();
        using FdLease lease = device.Borrow();
        KernelLog.Read(lease.Fd, data =>
        {
            Assert.IsTrue(KernelRecord.TryParse(data, out KernelRecord record));
            if (record.Text.StartsWith(source, StringComparison.Ordinal)) read.Append(record.Text[(source.Length + 2 + (read.Length == 0 ? 0 : 4))..]);
        });
        Assert.AreEqual(text, read.ToString());
    }

    [TestMethod]
    public void AMessageIsCompleteWithTheNextOneOrAfterAWhile()
    {
        Assert.AreEqual(long.MaxValue, _reader.DueAt);
        Add("14,1,1,-;melody-init: first", Now);
        Assert.IsEmpty(_reader.Take(Now, all: false, out _));
        Assert.AreEqual(Now + KernelLogReader.JoinDelayMs, _reader.DueAt);

        Add("14,2,1,-;melody-init: second", Now + 10);
        Assert.AreEqual("first", _reader.Take(Now + 10, all: false, out long sequence).Single().Text);
        Assert.AreEqual(1, sequence);

        // Each line gives the next one the same time.
        Add("14,3,1,-;melody-init:     line", Now + 200);
        Assert.IsEmpty(_reader.Take(Now + 399, all: false, out _));
        Assert.AreEqual("line", _reader.Take(Now + 400, all: false, out sequence).Single().Exception);
        Assert.AreEqual(3, sequence);
        Assert.AreEqual(long.MaxValue, _reader.DueAt);
    }

    [TestMethod]
    public void ANumberIsNeverPastAMessageThatIsStillOpen()
    {
        Add("6,1,1,-;before");
        Add("14,2,1,-;melody-init: open");
        Add("6,3,1,-;between");
        Assert.AreEqual("before", _reader.Take(Now, all: false, out long sequence).Single().Text);
        Assert.AreEqual(1, sequence, "A restart after this number still reads the open message and the one of the kernel.");

        Add("14,4,1,-;melody-init:     line");
        Add("14,5,1,-;melody-init: next");
        CollectionAssert.AreEqual(new[] { "open", "between" }, _reader.Take(Now, all: false, out sequence).Select(static message => message.Text).ToArray());
        Assert.AreEqual(4, sequence);
    }

    [TestMethod]
    public void AMessageThatIsCompleteWaitsForAnotherOneAroundIt()
    {
        Add("14,1,1,-;melody-init: one");
        Add("14,2,1,-;melody-system[9]: two");
        Add("14,3,1,-;melody-init:     one");
        Add("14,4,1,-;melody-init: three");
        // Number 2 is before the last line of the first message, and the message there is open.
        Assert.IsEmpty(_reader.Take(Now, all: false, out _));
        Add("14,5,1,-;melody-system[9]:     two");
        Add("14,6,1,-;melody-system[9]: four");
        Assert.IsEmpty(_reader.Take(Now, all: false, out _), "Number 5 is after the start of 'three', which is open.");
        Add("14,7,1,-;melody-init: five");
        CollectionAssert.AreEqual(new[] { "one", "two", "three" }, _reader.Take(Now, all: false, out long sequence).Select(static message => message.Text).ToArray());
        Assert.AreEqual(5, sequence);
    }

    [TestMethod]
    public void ASequenceGapDoesNotJoinALineToAnOlderMessage()
    {
        Add("11,1,1000,-;melody-system[604]: before the overwrite");
        // The missing records can include the first line of another message from this same process.
        Add("11,4,4000,-;melody-system[604]:     after the overwrite");

        IReadOnlyList<KernelMessage> messages = _reader.Take(Now, all: true, out long sequence);
        Assert.HasCount(2, messages);
        Assert.AreEqual("before the overwrite", messages[0].Text);
        Assert.IsNull(messages[0].Exception);
        Assert.AreEqual("after the overwrite", messages[1].Text);
        Assert.AreEqual(4, sequence);
    }

    [TestMethod]
    public void ALineWithoutItsMessageIsKept()
    {
        Add("14,1,1,-;melody-init: cut");
        Assert.HasCount(1, _reader.Take(Now, all: true, out _));
        Add("11,2,1,-;melody-init:        at Late()");
        Add("11,3,1,-;melody-init:        at Later()");
        KernelMessage message = _reader.Take(Now, all: true, out long sequence).Single();
        Assert.AreEqual(("   at Late()", "   at Later()", 3L), (message.Text, message.Exception, sequence));
    }

    [TestMethod]
    public void ManyMessagesDoNotWaitForAnOpenOne()
    {
        Add("14,1,1,-;melody-init: open");
        for (int i = 2; i <= 5000; i++) Add($"6,{i},1,-;noise");
        Assert.HasCount(5000, _reader.Take(Now, all: false, out long sequence));
        Assert.AreEqual(5000, sequence);
    }

    [TestMethod]
    public void TheLatestMessagesOfTheKernelLogAreShown()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        // As for the device, one read gives one record.
        Assert.AreEqual("(no logs)", Format(100, false));
        string[] records =
        [
            "14,0,1000,-;melody-init: [boot] first",
            "not a record",
            "12,1,2000,-;melody-system[604]: [input] No keyboard was found.",
            "4,2,3000,-;usb 1-1: a warning",
            "12,3,3000,-;melody-system[604]:     its line",
            "14,4,4000,-;melody-init: [boot] last",
        ];
        string input = "[       2ms] [WRN] [melody.system] [input] No keyboard was found.\n    its line";
        Assert.AreEqual($"[       3ms] [WRN] [kernel] usb 1-1: a warning\n[       4ms] [INF] [melody.init] [boot] last", Format(2, false, records));
        Assert.AreEqual($"{input}\n[       3ms] [WRN] [kernel] usb 1-1: a warning", Format(2, true, records));

        static string Format(int maxCount, bool warningsOnly, params string[] records)
        {
            (OwnedFd writer, OwnedFd device) = UnixSocket.SocketPair(SocketType.SeqPacket | SocketType.NonBlocking | SocketType.CloExec).ThrowIfError("create a socket pair");
            using (writer)
            using (device)
            using (FdPin writerPin = writer.Pin())
            using (FdPin devicePin = device.Pin())
            {
                foreach (string record in records) Assert.IsTrue(UnixSocket.SendMsg(writerPin.Fd, Encoding.UTF8.GetBytes(record)).IsSuccess);
                return KernelLog.FormatLatest(devicePin.Fd, maxCount, warningsOnly);
            }
        }
    }

    private void Add(string data, long now = Now)
    {
        Assert.IsTrue(KernelRecord.TryParse(Encoding.UTF8.GetBytes(data), out KernelRecord record));
        _reader.Add(in record, now);
    }

    private string[] Take(bool all, long expectedSequence)
    {
        string[] messages = _reader.Take(Now, all, out long sequence).Select(static message => message.Format()).ToArray();
        Assert.AreEqual(expectedSequence, sequence);
        return messages;
    }
}
