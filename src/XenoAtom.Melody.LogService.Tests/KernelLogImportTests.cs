// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.LogService.Tests;

/// <summary>The kernel logs that PID 1 copied in the boots before.</summary>
[TestClass]
public sealed class KernelLogImportTests
{
    private const string Boot1 = "3f0c2a5e-8d1b-4c60-9a57-0b7e4d1c2f33";
    private const string Boot2 = "91b7a1de-2f6e-4b0b-8a86-5b0f0c6d7e44";
    private const string Boot3 = "c2d5e8f0-1a3b-4c5d-9e7f-8a9b0c1d2e55";
    // 2026-12-22 20:00:00 UTC
    private const long Started = 1797969600000;

    private readonly string _directory = Directory.CreateTempSubdirectory("melody-log-").FullName;
    private readonly string _copies = Directory.CreateTempSubdirectory("melody-early-log-").FullName;

    [TestCleanup]
    public void Cleanup()
    {
        Directory.Delete(_directory, recursive: true);
        Directory.Delete(_copies, recursive: true);
    }

    [TestMethod]
    public void ABootWithoutSystemIsImportedOnce()
    {
        WriteCopy(Boot1, 3,
            "14,0,1000000,-;melody-init: [boot] #1 Melody starts.\n",
            "6,1,2000000,-;usb 1-1: new device\n SUBSYSTEM=usb\n DEVICE=c189:1\n",
            "11,2,3000000,-;melody-init: [supervisor] #6 Stage 2 failed.\n",
            "11,3,3000010,-;melody-init:     System.IO.IOException: d\\xc3\\xa9faut\n");

        string[] expected =
        [
            "The boot of 2026-12-22 20:00:00 UTC (kernel 7.3.10-0-lts) did not end normally.",
            "[    1000ms] [INF] [melody.init] [boot] #1 Melody starts.",
            "[    2000ms] [INF] [kernel] usb 1-1: new device",
            "[    3000ms] [ERR] [melody.init] [supervisor] #6 Stage 2 failed.\n    System.IO.IOException: défaut",
        ];
        using (LogStore store = Open(Boot2)) CollectionAssert.AreEqual(expected, Query(store, -1));
        // The copy is still there for the next boot, and for a restart of the service.
        using (LogStore store = Open(Boot2)) CollectionAssert.AreEqual(expected, Query(store, -1));
        using (LogStore store = Open(Boot3))
        {
            CollectionAssert.AreEqual(expected, Query(store, -2));
            StringAssert.Contains(Query(store, -3)[0], "no such boot");
        }
    }

    [TestMethod]
    public void ACopyContinuesAfterTheLastStoredMessage()
    {
        using (LogStore store = Open(Boot1))
        {
            var reader = new KernelLogReader();
            foreach (string data in (string[])["14,0,1,-;melody-init: zero", "14,1,1,-;melody-init: one"])
            {
                Assert.IsTrue(KernelRecord.TryParse(Encoding.UTF8.GetBytes(data), out KernelRecord record));
                reader.Add(in record, 0);
            }

            IReadOnlyList<KernelMessage> messages = reader.Take(0, all: true, out long sequence);
            StoredSource init = store.AddSource(LogStore.GetKernelSource(messages[0]));
            store.AddKernel([.. messages.Select(message => (init, message))], DateTime.UtcNow, sequence);
            store.End();
        }

        WriteCopy(Boot1, 3, "14,0,1,-;melody-init: zero\n", "14,1,1,-;melody-init: one\n", "14,2,1,-;melody-init: two\n", "6,3,1,-;reboot: Restarting system\n");
        using LogStore next = Open(Boot2);
        string[] lines = Query(next, -1);
        StringAssert.EndsWith(lines[0], "ended normally.", "The last messages come after the end.");
        CollectionAssert.AreEqual(new[] { "zero", "one", "two", "system" }, lines[1..].Select(static line => line.Split(' ')[^1]).ToArray());
    }

    [TestMethod]
    public void ACopyThatEndsInTheMiddleOfALineKeepsTheRecordsBefore()
    {
        WriteCopy(Boot1, 9, "14,0,1,-;melody-init: whole\n", "14,1,1,-;melody-init: only a pa");
        using (LogStore store = Open(Boot2)) Check(store, -1);
        using (LogStore store = Open(Boot3)) Check(store, -2);

        static void Check(LogStore store, int boot)
        {
            string[] lines = Query(store, boot);
            Assert.HasCount(2, lines);
            StringAssert.EndsWith(lines[1], "[melody.init] whole");
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("no line end")]
    [DataRow("something else\n")]
    [DataRow("melody-kernel-log 2 " + Boot1 + " 7.3.10-0-lts 1797969600000 1\n")]
    [DataRow("melody-kernel-log 1 " + Boot3 + " 7.3.10-0-lts 1797969600000 1\n", DisplayName = "The boot of another file")]
    [DataRow("melody-kernel-log 1 not-a-boot 7.3.10-0-lts 1797969600000 1\n")]
    [DataRow("melody-kernel-log 1 " + Boot1 + " 7.3.10-0-lts 99999999999999999 1\n")]
    [DataRow("melody-kernel-log 1 " + Boot1 + " 7.3.10-0-lts -1 1\n")]
    [DataRow("melody-kernel-log 1 " + Boot1 + " 7.3.10-0-lts 1797969600000\n")]
    public void ACopyWithAWrongFirstLineIsLeftOut(string header)
    {
        File.WriteAllText(Path.Combine(_copies, Boot1 + ".txt"), header + "14,0,1,-;melody-init: text\n");
        using LogStore store = Open(Boot2);
        StringAssert.Contains(Query(store, -1)[0], "no such boot");
        store.AddOwn(LogLevel.Info, "still works");
        StringAssert.EndsWith(Query(store, 0)[^1], "still works");
    }

    [TestMethod]
    public void ADamagedRecordDoesNotPreventTheOthers()
    {
        // The time of the first one is a valid number, but no valid date.
        WriteCopy(Boot1, 3, "14,0,922337203685477580,-;melody-init: too late\n", "14,1,1,-;melody-init: one\n");
        WriteCopy(Boot2, 3, "garbage\n", "14,x,1,-;melody-init: bad\n", "\n", "14,3,1,-;melody-init: three\n");
        using LogStore store = Open(Boot3);
        StringAssert.EndsWith(Query(store, -1)[^1], "three");
        store.AddOwn(LogLevel.Info, "still works");
        StringAssert.EndsWith(Query(store, 0)[^1], "still works");
    }

    [TestMethod]
    public void TheCopyOfTheRunningBootHasWhatTheKernelOverwrote()
    {
        // System starts after a long stay in the recovery console, in a boot whose clock is wrong.
        WriteCopy(Boot2, 0, Started + 60_000, "14,0,1,-;melody-init: another boot\n");
        WriteCopy(Boot1, 2, "14,0,1000000,-;melody-init: zero\n", "14,1,2000000,-;melody-init: one\n", "11,2,2000100,-;melody-system[604]: two\n");
        using (LogStore store = Open(Boot1))
        {
            Assert.AreEqual(2, store.KernelSequence, "The service continues in the kernel log after the copy.");
            CollectionAssert.AreEqual(new[] { "zero", "one", "two" }, Query(store, 0)[1..].Select(static line => line.Split(' ')[^1]).ToArray());
            StringAssert.EndsWith(Query(store, -1)[^1], "another boot");
        }

        using (LogStore store = Open(Boot1)) Assert.HasCount(4, Query(store, 0));
        using (LogStore store = Open(Boot3)) StringAssert.EndsWith(Query(store, -1)[^1], "two");
    }

    [TestMethod]
    public void ACopyThatIsReadLateComesBeforeTheRunningBoot()
    {
        using (LogStore store = Open(Boot2)) store.AddOwn(LogLevel.Info, "running");
        WriteCopy(Boot1, 0, "14,0,1,-;melody-init: before\n");
        using (LogStore store = Open(Boot2))
        {
            store.AddOwn(LogLevel.Info, "still running");
            CollectionAssert.AreEqual(new[] { "running", "still running" }, Query(store, 0)[1..].Select(static line => line[(line.IndexOf("[log] ", StringComparison.Ordinal) + 6)..]).ToArray());
            StringAssert.EndsWith(Query(store, -1)[^1], "before");
        }

        using (LogStore store = Open(Boot3)) StringAssert.EndsWith(Query(store, -1)[^1], "still running");
    }

    [TestMethod]
    public void ACopyThatIsLargerThanTheStoreIsImported()
    {
        const int Count = 2000;
        string text = new('x', 800);
        WriteCopy(Boot1, Count - 1, [.. Enumerable.Range(0, Count).Select(i => $"6,{i},{i},-;{text} number-{i}\n")]);
        using LogStore store = Open(Boot2, 256 * 1024);
        StringAssert.EndsWith(Query(store, -1)[^1], $"number-{Count - 1}");
    }

    [TestMethod]
    public void SeveralBootsKeepTheirOrder()
    {
        WriteCopy(Boot2, 0, Started + 60_000, "14,0,1,-;melody-init: later\n");
        WriteCopy(Boot1, 0, Started, "14,0,1,-;melody-init: earlier\n");
        using LogStore store = Open(Boot3);
        StringAssert.EndsWith(Query(store, -1)[^1], "later");
        StringAssert.EndsWith(Query(store, -2)[^1], "earlier");
    }

    [TestMethod]
    public void MessagesThatTheKernelOverwroteAreReported()
    {
        WriteCopy(Boot1, 6, "14,5,1000,-;melody-init: five\n", "14,6,2000,-;melody-init: six\n");
        using LogStore store = Open(Boot2);
        string[] lines = Query(store, -1);
        Assert.HasCount(4, lines);
        StringAssert.EndsWith(lines[1], LogStore.OverwrittenText);
        StringAssert.EndsWith(lines[2], "five");
    }

    [TestMethod]
    public void AGapInTheMiddleOfACopyIsReportedThere()
    {
        // PID 1 adds to its copy, and the kernel can overwrite records in between. The first message lost its last line.
        WriteCopy(Boot1, 9, "14,0,1000,-;melody-init: zero\n", "14,1,1000,-;melody-init:     one\n", "14,7,2000,-;melody-init:     seven\n", "14,8,3000,-;melody-init: eight\n");
        using LogStore store = Open(Boot2);
        string[] lines = Query(store, -1);
        CollectionAssert.AreEqual(new[] { "[melody.init] zero\n    one", $"[melody.log] [log] {LogStore.OverwrittenText}", "[melody.init] seven", "[melody.init] eight" },
            lines[1..].Select(static line => line[(line.IndexOf("] [", 10, StringComparison.Ordinal) + 8)..]).ToArray(), string.Join('\n', lines));
    }

    [TestMethod]
    public void ALongCopyIsStoredInOrderAndNotAgainAfterItWasRemoved()
    {
        const int Count = 6000;
        WriteCopy(Boot1, Count - 1, [.. Enumerable.Range(0, Count).Select(static i => $"14,{i},{i},-;melody-init: number-{i}\n")]);
        using (LogStore store = Open(Boot2))
        {
            string[] lines = Query(store, -1, 1000);
            CollectionAssert.AreEqual(Enumerable.Range(Count - 1000, 1000).Select(static i => $"number-{i}").ToArray(), lines[1..].Select(static line => line.Split(' ')[^1]).ToArray());
        }

        // A small store only has space for the messages of the running boot.
        string text = new('x', 1000);
        using (LogStore store = Open(Boot2, 256 * 1024))
        {
            for (int i = 0; i < 1500; i++)
            {
                store.AddOwn(LogLevel.Info, text);
                if (i % 50 == 0) store.Commit();
            }
        }

        using (LogStore store = Open(Boot3, 256 * 1024))
        {
            StringAssert.EndsWith(Query(store, -1)[^1], text, "An old boot must not come back as the newest one.");
            Assert.HasCount(1, Query(store, -2), "Its row stays without messages as long as the copy exists.");
        }
    }

    [TestMethod]
    public void ANewDatabaseGetsTheCopiesAgain()
    {
        WriteCopy(Boot1, 0, "14,0,1,-;melody-init: kept twice\n");
        using (LogStore store = Open(Boot2)) StringAssert.EndsWith(Query(store, -1)[^1], "kept twice");
        File.WriteAllText(Path.Combine(_directory, LogStore.FileName), new string('x', 4096));
        using (LogStore store = Open(Boot2)) StringAssert.EndsWith(Query(store, -1)[^1], "kept twice");
    }

    [TestMethod]
    public void WithoutADirectoryNothingFails()
    {
        using var store = new LogStore(new LogStoreOptions(_directory, 1024 * 1024, Boot2, "6.0", CopyDirectory: Path.Combine(_copies, "missing")));
        Assert.HasCount(1, Query(store, 0));
    }

    private void WriteCopy(string bootId, long last, params string[] records) => WriteCopy(bootId, last, Started, records);

    private void WriteCopy(string bootId, long last, long started, params string[] records) =>
        File.WriteAllText(Path.Combine(_copies, bootId + KernelLogCopyHeader.Extension), new KernelLogCopyHeader(bootId, "7.3.10-0-lts", started, last).Format() + string.Concat(records));

    private LogStore Open(string bootId, long maxBytes = 16 * 1024 * 1024) => new(new LogStoreOptions(_directory, maxBytes, bootId, "6.0", CopyDirectory: _copies));

    private static string[] Query(LogStore store, int boot, int count = 100) => [.. store.Query(new LogQuery(1, boot, false, count))];
}
