// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using LogQuery = XenoAtom.Melody.Contracts.LogQuery;
using LogSource = XenoAtom.Melody.Contracts.LogSource;
using Protocol = XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.LogService.Tests;

/// <summary>The turns of the server, one after the other, without the loop of the service.</summary>
[TestClass]
public sealed class LogServerTests
{
    private const long MaxBytes = 16 * 1024 * 1024;

    private readonly string _directory = Directory.CreateTempSubdirectory("melody-server-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_directory, recursive: true);

    [TestMethod]
    public void KernelReplayUsesSequenceNumbersNotTimestamps()
    {
        ReplayKernel("6,0,100,-;first", "6,1,90,-;second");
        ReplayKernel("6,0,100,-;first", "6,1,90,-;second", "6,2,90,-;same-time", "6,3,80,-;earlier");
        using var database = new Database(Path.Combine(_directory, LogStore.FileName));
        Assert.AreEqual(4, database.GetInt64("SELECT count(*) FROM log"));
        Assert.AreEqual(4, database.GetInt64("SELECT count(DISTINCT text) FROM log"));
    }

    [TestMethod]
    public void TheMessagesOfPid1AndSystemComeFromTheKernelLog()
    {
        string[] lines = ReplayKernel(
            "14,0,1000,-;melody-init: [boot] #1 Melody starts.",
            "11,1,2000,-;melody-system[604]: [display] The display cannot start.",
            "6,2,3000,-;usb 1-1: new device\n SUBSYSTEM=usb",
            @"11,3,4000,-;melody-system[604]:     System.IO.IOException: d\xc3\xa9faut",
            "14,4,5000,-;systemd[1]: another process");
        CollectionAssert.AreEqual(
            new[]
            {
                "[       1ms] [INF] [melody.init] [boot] #1 Melody starts.",
                "[       2ms] [ERR] [melody.system] [display] The display cannot start.\n    System.IO.IOException: défaut",
                "[       3ms] [INF] [kernel] usb 1-1: new device",
            },
            lines);
    }

    [TestMethod]
    public void TheLastMessagesOfSystemAreStoredWhenItCrashes()
    {
        string[] lines = ReplayKernel(isCrash: true,
            "10,0,1000,-;melody-system[604]: [system] Stage 2 cannot continue.",
            "10,1,1001,-;melody-system[604]:     System.InvalidOperationException: test",
            "11,2,2000,-;melody-init: [supervisor] #6 Stage 2 exited unexpectedly.");
        CollectionAssert.AreEqual(
            new[]
            {
                "[       1ms] [FTL] [melody.system] [system] Stage 2 cannot continue.\n    System.InvalidOperationException: test",
                "[       2ms] [ERR] [melody.init] [supervisor] #6 Stage 2 exited unexpectedly.",
            },
            lines);
    }

    [TestMethod]
    public void MessagesThatTheKernelOverwroteAreReported()
    {
        Assert.HasCount(1, ReplayKernel("6,0,1000,-;first"));
        Assert.HasCount(2, ReplayKernel("6,0,1000,-;first", "6,1,1000,-;second"));
        string[] lines = ReplayKernel("6,3,1000,-;fourth");
        Assert.HasCount(4, lines);
        Assert.AreEqual(1, CountWarnings(lines));

        // Each gap once, and not what was stored before the kernel overwrote it.
        lines = ReplayKernel("6,2,1000,-;third", "6,3,1000,-;fourth", "6,7,1000,-;eighth", "6,8,1000,-;ninth");
        Assert.HasCount(7, lines);
        Assert.AreEqual(2, CountWarnings(lines));

        static int CountWarnings(string[] lines) => lines.Count(static line => line.EndsWith(LogStore.OverwrittenText, StringComparison.Ordinal));
    }

    [TestMethod]
    public void AQueryWaitsForNoMoreLinesOfTheKernelLog()
    {
        using var kernel = new TestSource();
        Assert.IsTrue(kernel.TrySend("6,0,1,-;one"u8));
        using LogServer server = Open(kernelLog: kernel.Copy());
        Assert.IsNotEmpty(GetNumbersAfter(server.Run(commit: false, completeKernel: true)));

        string[] GetNumbersAfter(LogTurn turn)
        {
            Assert.IsFalse(turn.HasMore);
            return server.Store.QueryLines(0, 100)[1..];
        }
    }

    [TestMethod]
    public void MessagesStayInTheSocketUntilTheyAreStored()
    {
        using var source = new TestSource();
        using LogServer server = Open();
        Assert.IsTrue(server.AddSource(Create("demo", 7), source.Copy()));
        for (int i = 0; i < 3; i++) Assert.IsTrue(source.TrySend(i));
        int size = source.WaitingBytes;

        LogTurn turn = server.Run(commit: false, completeKernel: false);
        Assert.AreEqual(size, source.WaitingBytes);
        Assert.IsLessThanOrEqualTo(Environment.TickCount64 + 1000, turn.WakeAt, "At most a second until the commit.");
        long last = server.Run(commit: true, completeKernel: false).LastId;
        Assert.AreEqual(turn.LastId + 3, last);
        Assert.AreEqual(0, source.WaitingBytes);

        Assert.IsTrue(source.TrySend(3, LogLevel.Error));
        Assert.AreEqual(last + 1, server.Run(commit: false, completeKernel: false).LastId, "An error does not wait.");
        Assert.AreEqual(0, source.WaitingBytes);
    }

    [TestMethod]
    public void AFewHundredMessagesDoNotWaitForASecond()
    {
        using var source = new TestSource();
        using LogServer server = Open();
        server.AddSource(Create("demo", 7), source.Copy());
        for (int i = 0; i < LogServer.MaxMessagesPerTurn; i++) Assert.IsTrue(source.TrySend(i));
        server.Run(commit: false, completeKernel: false);
        Assert.AreEqual(0, source.WaitingBytes);
        CollectionAssert.AreEqual(Enumerable.Range(0, LogServer.MaxMessagesPerTurn).ToArray(), GetNumbers(server.Store));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "The process dies between the peek and the commit")]
    [DataRow(true, DisplayName = "The process dies between the commit and the removal")]
    public void ADeadProcessLosesNoMessage(bool isStored)
    {
        using var source = new TestSource();
        using LogServer dead = Open();
        dead.AddSource(Create("demo", 7), source.Copy());
        for (int i = 0; i < 100; i++) Assert.IsTrue(source.TrySend(i));
        dead.Run(commit: false, completeKernel: false);
        if (isStored) dead.Store.Commit();
        // Its files as they are at this moment. The first server lives on, but only this copy counts.
        string copy = CopyFiles();
        try
        {
            for (int i = 100; i < 200; i++) Assert.IsTrue(source.TrySend(i));
            using LogServer next = Open(directory: copy);
            next.AddSource(Create("demo", 7), source.Copy());
            Assert.IsFalse(next.Run(commit: true, completeKernel: false).HasMore);
            Assert.AreEqual(0, source.WaitingBytes);

            // Twice is accepted for what the first one had just stored.
            int[] numbers = GetNumbers(next.Store);
            CollectionAssert.AreEqual(Enumerable.Range(0, 200).ToArray(), numbers.Distinct().ToArray());
            Assert.HasCount(isStored ? 300 : 200, numbers);
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
        }
    }

    [TestMethod]
    public void TheSameSocketIsOnlyAddedOnce()
    {
        using var source = new TestSource();
        using LogServer server = Open();
        Assert.IsTrue(server.AddSource(Create("demo", 7), source.Copy()));
        Assert.IsTrue(source.TrySend(1));
        Assert.IsFalse(server.AddSource(Create("demo", 7), source.Copy()));
        Assert.IsTrue(source.TrySend(2));
        server.Run(commit: true, completeKernel: false);
        CollectionAssert.AreEqual(new[] { 1, 2 }, GetNumbers(server.Store));
    }

    [TestMethod]
    public void OnlyASocketWithPacketsCanBeASource()
    {
        using LogServer server = Open();
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        (OwnedFd one, OwnedFd other) = UnixSocket.SocketPair(SocketType.Stream | SocketType.CloExec).ThrowIfError("socketpair");
        using (one)
        {
            JsonRpcException error = Assert.ThrowsExactly<JsonRpcException>(() => server.AddSource(Create("demo", 7), other));
            Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, error.Code);
            Assert.IsFalse(other.TryBorrow(out _), "The server owns it, also after an error.");
        }
    }

    [TestMethod]
    public void AnInvalidMessageHarmsNoOtherOne()
    {
        using var source = new TestSource();
        using LogServer server = Open();
        server.AddSource(Create("bad", 66), source.Copy());
        foreach (byte[] packet in (byte[][])[[], [1], [0, 0, 0, 0, 1, 2, 3], TestSource.CreatePacket(1), new byte[LogServiceProtocol.MaxPacketSize + 1], [], TestSource.CreatePacket(2), []])
            Assert.IsTrue(source.TrySend(packet));

        // The ends of the packets have to be right for the peek and for the removal.
        server.Run(commit: true, completeKernel: false);
        Assert.IsTrue(source.TrySend(3));
        source.Close();
        LogTurn turn = server.Run(commit: true, completeKernel: false);
        Assert.IsFalse(turn.HasOpenSources);
        string[] lines = server.Store.QueryLines(0, 1000);
        CollectionAssert.AreEqual(new[] { 1, 2, 3 }, GetNumbers(server.Store));
        Assert.HasCount(1, lines.Where(static line => line.Contains("bad (66): The source sent a message that is not valid", StringComparison.Ordinal)).ToArray());
    }

    [TestMethod]
    public void PacketsThatAreNotStoredLeaveTheSocketToo()
    {
        using var source = new TestSource();
        using LogServer server = Open();
        server.AddSource(Create("bad", 66), source.Copy());
        Assert.IsTrue(source.TrySend([1]));
        server.Run(commit: true, completeKernel: false);
        // The note about invalid messages is stored, so these cause no new one. System waits until the socket of a process that has ended is empty.
        Assert.IsTrue(source.TrySend([1, 2, 3]));
        Assert.IsTrue(source.TrySend(new byte[LogServiceProtocol.MaxPacketSize + 1]));
        source.Close();
        LogTurn turn = server.Run(commit: false, completeKernel: false);
        Assert.IsGreaterThan(0, source.WaitingBytes);
        Assert.IsTrue(turn.HasOpenSources);
        Thread.Sleep((int)Math.Max(turn.WakeAt - Environment.TickCount64, 0));
        Assert.IsFalse(server.Run(commit: false, completeKernel: false).HasOpenSources);
        Assert.AreEqual(0, source.WaitingBytes);

        // The same for those over the limit.
        using var noisy = new TestSource();
        server.AddSource(Create("noisy", 6), noisy.Copy());
        for (int sent = 0; sent < RateLimit.MaxMessages + 100; server.Run(commit: false, completeKernel: false))
        {
            while (sent < RateLimit.MaxMessages + 100 && noisy.TrySend(1)) sent++;
        }

        server.Run(commit: true, completeKernel: false);
        Assert.AreEqual(0, noisy.WaitingBytes);
    }

    [TestMethod]
    public void EmptyPacketsBeforeTheEndHideNoMessage()
    {
        using var source = new TestSource();
        Assert.IsTrue(source.TrySend([]));
        Assert.IsTrue(source.TrySend(1));
        Assert.IsTrue(source.TrySend([]));
        Assert.IsTrue(source.TrySend(2));
        source.Close();
        using LogServer server = Open();
        server.AddSource(Create("demo", 7), source.Copy());
        Assert.IsFalse(server.Run(commit: true, completeKernel: false).HasOpenSources);
        CollectionAssert.AreEqual(new[] { 1, 2 }, GetNumbers(server.Store));
    }

    [TestMethod]
    public void DescriptorsOfASourceAreNotKept()
    {
        using var source = new TestSource();
        using LogServer server = Open();
        // Before the service has the socket, nobody refuses them.
        source.SendDescriptor(TestSource.CreatePacket(1)).ThrowIfError("send");
        server.AddSource(Create("demo", 7), source.Copy());
        int before = Directory.GetFiles("/proc/self/fd").Length;
        for (int i = 0; i < 20; i++)
        {
            // Linux 6.16 or later refuses them.
            LinuxResult<int> sent = source.SendDescriptor(TestSource.CreatePacket(2));
            Assert.IsTrue(sent.IsSuccess || sent.Error == LinuxError.OperationNotPermitted, sent.IsError ? sent.Error.ToString() : null);
        }

        Assert.IsTrue(source.TrySend(3));
        server.Run(commit: true, completeKernel: false);
        Assert.IsLessThanOrEqualTo(before, Directory.GetFiles("/proc/self/fd").Length);
        int[] numbers = GetNumbers(server.Store);
        Assert.AreEqual(1, numbers[0]);
        Assert.AreEqual(3, numbers[^1]);
    }

    [TestMethod]
    public void ASourceThatSendsTooMuchDelaysNoOtherOne()
    {
        using var noisy = new TestSource();
        using var quiet = new TestSource();
        using LogServer server = Open();
        server.AddSource(Create("noisy", 6), noisy.Copy());
        server.AddSource(Create("quiet", 7), quiet.Copy());
        int sent = 0;
        bool isQuietSent = false;
        while (sent < RateLimit.MaxMessages + 10)
        {
            while (sent < RateLimit.MaxMessages + 10 && noisy.TrySend(sent % 1000)) sent++;
            // Its message waits behind thousands of the other one.
            if (sent > 5000 && !isQuietSent) isQuietSent = quiet.TrySend(1);
            server.Run(commit: false, completeKernel: false);
        }

        // Even the loss that a refused message reports must not create a message for each packet.
        for (int i = 0; i < 10; i++) Assert.IsTrue(noisy.TrySend(TestSource.CreatePacket(1, lost: 1)));
        server.End();
        using LogServer next = Open(bootId: "boot-2");
        string[] lines = next.Store.QueryLines(-1, 1000);
        Assert.HasCount(1, lines.Where(static line => line.Contains("noisy (6): 20 messages were left out", StringComparison.Ordinal)).ToArray());
        Assert.HasCount(1, lines.Where(static line => line.Contains("noisy (6): 10 messages were lost", StringComparison.Ordinal)).ToArray());
        Assert.HasCount(1, next.Store.QueryAll(new LogQuery(-1, Component: "quiet")));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void OnlyAStopMarksTheBoot(bool isStop)
    {
        using var source = new TestSource();
        using (LogServer server = Open())
        {
            server.AddSource(Create("demo", 7), source.Copy());
            Assert.IsTrue(source.TrySend(1));
            if (isStop)
            {
                server.End();
            }
            else
            {
                Assert.IsTrue(server.Run(commit: true, completeKernel: false).HasOpenSources);
                server.EndWithoutSystem(isTimeOver: true);
            }
        }

        // A second process in the same boot removes the mark.
        using (LogServer next = Open(bootId: "boot-2"))
        {
            string[] lines = next.Store.QueryLines(-1, 100);
            StringAssert.EndsWith(lines[0], isStop ? " ended normally." : "did not end normally.");
            StringAssert.EndsWith(lines[1], "number-000001");
            Assert.AreEqual(!isStop, lines.Any(static line => line.Contains("ran out of time while stopping", StringComparison.Ordinal)));
            next.End();
        }

        using LogServer again = Open(bootId: "boot-2");
        Assert.IsNull(again.Store.ReadAllBoots()[0].Ended);
    }

    [TestMethod]
    public void AStopWithASourceThatNeverStopsHasAnEnd()
    {
        using var source = new TestSource();
        using LogServer server = Open();
        server.AddSource(Create("endless", 7), source.Copy());
        using var isOver = new ManualResetEventSlim();
        var sender = new Thread(() =>
        {
            while (!isOver.IsSet) source.TrySend(1);
        });
        sender.Start();
        long start = Environment.TickCount64;
        server.End();
        long time = Environment.TickCount64 - start;
        isOver.Set();
        sender.Join();
        // System gives the service two seconds.
        Assert.IsLessThan(1900, time);
    }

    private LogServer Open(string bootId = "boot-1", string? directory = null, OwnedFd? kernelLog = null) =>
        new(new LogStore(new LogStoreOptions(directory ?? _directory, MaxBytes, bootId, "6.0")), new OwnLogWriter(static () => { }), kernelLog);

    private static LogSource Create(string component, int processId) => new(component, "1.0.0", component, processId);

    private static int[] GetNumbers(LogStore store) =>
        [.. store.QueryAll(new LogQuery(Count: 1000)).Where(static entry => entry.Text.StartsWith("number-", StringComparison.Ordinal)).OrderBy(static entry => entry.Id).Select(static entry => int.Parse(entry.Text.AsSpan(7)))];

    private string CopyFiles()
    {
        string copy = Directory.CreateTempSubdirectory("melody-server-").FullName;
        foreach (string path in Directory.GetFiles(_directory)) File.Copy(path, Path.Combine(copy, Path.GetFileName(path)));
        return copy;
    }

    private string[] ReplayKernel(params string[] records) => ReplayKernel(isCrash: false, records);

    /// <summary>Runs a server once, with these records in the kernel log.</summary>
    /// <returns>The messages in the store.</returns>
    private string[] ReplayKernel(bool isCrash, params string[] records)
    {
        using var kernel = new TestSource();
        foreach (string record in records) Assert.IsTrue(kernel.TrySend(Encoding.UTF8.GetBytes(record)));
        using (LogServer server = Open(kernelLog: kernel.Copy()))
        {
            if (isCrash)
            {
                server.Run(commit: true, completeKernel: false);
                server.EndWithoutSystem(isTimeOver: false);
            }
            else
            {
                server.End();
            }
        }

        using LogServer reopened = Open();
        return reopened.Store.QueryLines(0, 1000)[1..];
    }

    [TestMethod]
    public void TheRateLimitTellsHowManyMessagesItRefused()
    {
        var limit = new RateLimit();
        for (int i = 0; i < RateLimit.MaxMessages; i++) Assert.IsTrue(limit.TryTake(1000, out _));
        for (int i = 0; i < 5; i++) Assert.IsFalse(limit.TryTake(1000 + RateLimit.WindowMs - 1, out _));
        Assert.IsTrue(limit.TryTake(1000 + RateLimit.WindowMs, out int suppressed));
        Assert.AreEqual(5, suppressed);
        Assert.AreEqual(0, limit.Reset());
    }

    [TestMethod]
    public void ThePacketsSurviveARoundTrip()
    {
        var source = new Protocol.LogSource("melody.system", "gen-1", "XenoAtom.Melody.System", 42);
        Assert.IsTrue(LogServiceProtocol.TryDecodeSource(LogServiceProtocol.EncodeSource(source), out Protocol.LogSource decodedSource));
        Assert.AreEqual(source, decodedSource);

        var query = new Protocol.LogQuery(7, -1, true, 100);
        Assert.IsTrue(LogServiceProtocol.TryDecodeQuery(LogServiceProtocol.EncodeQuery(query), out Protocol.LogQuery decodedQuery));
        Assert.AreEqual(query, decodedQuery);

        byte[] answer = LogServiceProtocol.EncodeAnswer(7, "réponse");
        Assert.IsTrue(LogServiceProtocol.TryDecodeAnswer(answer, 7, out string text));
        Assert.AreEqual("réponse", text);
        Assert.IsFalse(LogServiceProtocol.TryDecodeAnswer(answer, 8, out _));
        Assert.IsFalse(LogServiceProtocol.TryDecodeSource(answer, out _));
        Assert.IsFalse(LogServiceProtocol.TryDecodeQuery([], out _));
    }
}
