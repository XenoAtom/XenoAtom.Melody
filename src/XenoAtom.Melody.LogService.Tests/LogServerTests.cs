// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.LogService.Tests;

[TestClass]
public sealed class LogServerTests
{
    [TestMethod]
    public void KernelReplayUsesSequenceNumbersNotTimestamps()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        string directory = Directory.CreateTempSubdirectory("melody-kernel-").FullName;
        try
        {
            ReplayKernel(directory, "6,0,100,-;first", "6,1,90,-;second");
            ReplayKernel(directory, "6,0,100,-;first", "6,1,90,-;second", "6,2,90,-;same-time", "6,3,80,-;earlier");
            using var database = new Database(Path.Combine(directory, LogStore.FileName));
            Assert.AreEqual(4, database.GetInt64("SELECT count(*) FROM log"));
            Assert.AreEqual(4, database.GetInt64("SELECT count(DISTINCT text) FROM log"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void TheMessagesOfPid1AndSystemComeFromTheKernelLog()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        string directory = Directory.CreateTempSubdirectory("melody-kernel-").FullName;
        try
        {
            string[] lines = ReplayKernel(directory,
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
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void TheLastMessagesOfSystemAreStoredWhenItCrashes()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        string directory = Directory.CreateTempSubdirectory("melody-kernel-").FullName;
        try
        {
            string[] lines = ReplayKernel(directory, isCrash: true,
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
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void MessagesThatTheKernelOverwroteAreReported()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        string directory = Directory.CreateTempSubdirectory("melody-kernel-").FullName;
        try
        {
            Assert.HasCount(1, ReplayKernel(directory, "6,0,1000,-;first"));
            Assert.HasCount(2, ReplayKernel(directory, "6,0,1000,-;first", "6,1,1000,-;second"));
            string[] lines = ReplayKernel(directory, "6,3,1000,-;fourth");
            Assert.HasCount(4, lines);
            Assert.AreEqual(1, CountWarnings(lines));

            // Each gap once, and not what was stored before the kernel overwrote it.
            lines = ReplayKernel(directory, "6,2,1000,-;third", "6,3,1000,-;fourth", "6,7,1000,-;eighth", "6,8,1000,-;ninth");
            Assert.HasCount(7, lines);
            Assert.AreEqual(2, CountWarnings(lines));

            static int CountWarnings(string[] lines) => lines.Count(static line => line.EndsWith(LogStore.OverwrittenText, StringComparison.Ordinal));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [TestMethod]
    public void AnAnswerHasTheWholeKernelLogAlsoRightAfterTheStart()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        string directory = Directory.CreateTempSubdirectory("melody-kernel-").FullName;
        try
        {
            using var store = new LogStore(new LogStoreOptions(directory, 1024 * 1024, "boot", "6.0"));
            (OwnedFd client, OwnedFd control) = UnixSocket.SocketPair().ThrowIfError("control");
            (OwnedFd writer, OwnedFd kernel) = UnixSocket.SocketPair(SocketType.SeqPacket | SocketType.NonBlocking | SocketType.CloExec).ThrowIfError("kernel");
            using (client)
            using (writer)
            using (var server = new LogServer(store, control, kernel))
            using (FdPin source = writer.Pin())
            using (FdPin service = client.Pin())
            {
                // As many as the socket takes.
                int count = 0;
                while (UnixSocket.SendMsg(source.Fd, Encoding.UTF8.GetBytes($"6,{count},{count},-;number-{count}")).IsSuccess) count++;
                Assert.IsGreaterThan(LogServer.MaxMessagesPerTurn, count);
                UnixSocket.SendMsg(service.Fd, LogServiceProtocol.EncodeQuery(new LogQuery(1, 0, false, 1))).ThrowIfError("ask");
                UnixSocket.SendMsg(service.Fd, [(byte)LogControl.Stop]).ThrowIfError("stop");
                server.Run();

                var text = new StringBuilder();
                byte[] buffer = new byte[LogServiceProtocol.MaxPacketSize];
                for (string part = "start"; part.Length > 0; text.Append(part))
                {
                    using UnixRecvResult packet = UnixSocket.RecvMsg(service.Fd, buffer, maxFds: 0, MsgFlags.DontWait).ThrowIfError("get the answer");
                    Assert.IsTrue(LogServiceProtocol.TryDecodeAnswer(buffer.AsSpan(0, packet.BytesReceived), 1, out part));
                }

                StringAssert.EndsWith(text.ToString(), $"number-{count - 1}\n");
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static string[] ReplayKernel(string directory, params string[] records) => ReplayKernel(directory, isCrash: false, records);

    /// <summary>Runs a service once, with these records in the kernel log.</summary>
    /// <returns>The messages in the store.</returns>
    private static string[] ReplayKernel(string directory, bool isCrash, params string[] records)
    {
        using var store = new LogStore(new LogStoreOptions(directory, 1024 * 1024, "boot", "6.0"));
        (OwnedFd client, OwnedFd control) = UnixSocket.SocketPair().ThrowIfError("control");
        (OwnedFd writer, OwnedFd kernel) = UnixSocket.SocketPair(SocketType.SeqPacket | SocketType.NonBlocking | SocketType.CloExec).ThrowIfError("kernel");
        using (client)
        using (writer)
        using (var server = new LogServer(store, control, kernel))
        using (FdPin source = writer.Pin())
        {
            foreach (string record in records) Assert.IsTrue(UnixSocket.SendMsg(source.Fd, Encoding.UTF8.GetBytes(record)).IsSuccess);
            if (isCrash)
            {
                client.Dispose();
            }
            else
            {
                using FdPin service = client.Pin();
                Assert.IsTrue(UnixSocket.SendMsg(service.Fd, [(byte)LogControl.Stop]).IsSuccess);
            }

            server.Run();
        }

        // As the program does. Only a stop also closes the store.
        store.Dispose();
        using var reopened = new LogStore(new LogStoreOptions(directory, 1024 * 1024, "boot", "6.0"));
        return [.. reopened.Query(new LogQuery(1, 0, false, 1000)).Skip(1)];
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
        var source = new LogSource("melody.system", "gen-1", "XenoAtom.Melody.System", 42);
        Assert.IsTrue(LogServiceProtocol.TryDecodeSource(LogServiceProtocol.EncodeSource(source), out LogSource decodedSource));
        Assert.AreEqual(source, decodedSource);

        var query = new LogQuery(7, -1, true, 100);
        Assert.IsTrue(LogServiceProtocol.TryDecodeQuery(LogServiceProtocol.EncodeQuery(query), out LogQuery decodedQuery));
        Assert.AreEqual(query, decodedQuery);

        byte[] answer = LogServiceProtocol.EncodeAnswer(7, "réponse");
        Assert.IsTrue(LogServiceProtocol.TryDecodeAnswer(answer, 7, out string text));
        Assert.AreEqual("réponse", text);
        Assert.IsFalse(LogServiceProtocol.TryDecodeAnswer(answer, 8, out _));
        Assert.IsFalse(LogServiceProtocol.TryDecodeSource(answer, out _));
        Assert.IsFalse(LogServiceProtocol.TryDecodeQuery([], out _));
    }

    [TestMethod]
    public void AStopStoresWhatTheSourcesSent()
    {
        using var service = new Service();
        // As with System, the messages are sent before the service has the socket, or even runs.
        LogServiceWriter writer = service.CreateWriter(out OwnedFd receiver);
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        Assert.IsTrue(SystemLog.Start(TextWriter.Null, service: writer));
        Logger logger = LogManager.GetLogger("test");
        logger.Debug("too detailed");
        logger.Info("early");
        service.AddSource(new LogSource("melody.init", "", "init", 1), receiver);
        service.Start();
        logger.Warn("late");
        // Closes the socket: the service still has to read the rest.
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        service.Stop();

        string[] lines = service.ReadLines();
        Assert.HasCount(3, lines, string.Join('\n', lines));
        StringAssert.EndsWith(lines[0], "ended normally.");
        StringAssert.EndsWith(lines[1], "[INF] [melody.init] [test] early");
        StringAssert.EndsWith(lines[2], "[WRN] [melody.init] [test] late");
    }

    [TestMethod]
    public void TheEndOfSystemDoesNotTakeTheMessagesOfTheOthersWithIt()
    {
        using var service = new Service();
        LogServiceWriter writer = service.CreateWriter(out OwnedFd receiver);
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        Assert.IsTrue(SystemLog.Start(TextWriter.Null, service: writer));
        Logger logger = LogManager.GetLogger("test");
        service.AddSource(new LogSource("melody.demo", "", "demo", 7), receiver);
        service.Start();
        logger.Info("before");
        Assert.IsTrue(service.WaitFor("before"));
        service.CloseControl();
        // PID 1 ends this process a little later than System.
        Thread.Sleep(200);
        logger.Info("after");
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        service.WaitForEnd();

        string[] lines = service.ReadLines();
        Assert.HasCount(3, lines, string.Join('\n', lines));
        StringAssert.EndsWith(lines[0], "did not end normally.");
        StringAssert.EndsWith(lines[1], "before");
        StringAssert.EndsWith(lines[2], "after");
    }

    [TestMethod]
    public void ASourceThatStaysOpenDoesNotKeepTheServiceAlive()
    {
        using var service = new Service();
        (OwnedFd writer, OwnedFd receiver) = UnixSocket.SocketPair().ThrowIfError("create a socket pair");
        using (writer)
        {
            service.AddSource(new LogSource("stuck", "", "stuck", 7), receiver);
            service.Start();
            Assert.IsTrue(service.WaitFor("The boot of"));
            long start = Environment.TickCount64;
            service.CloseControl();
            service.WaitForEnd();
            // PID 1 kills the service after 2 seconds, and its last messages are lost then.
            Assert.IsLessThan(2000, Environment.TickCount64 - start);
        }

        Assert.IsTrue(service.ReadLines().Any(static line => line.Contains("ran out of time while stopping", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void AFullSocketDoesNotBlockAndTheLossIsReported()
    {
        using var service = new Service();
        LogServiceWriter writer = service.CreateWriter(out OwnedFd receiver);
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        Assert.IsTrue(SystemLog.Start(TextWriter.Null, service: writer));
        Logger logger = LogManager.GetLogger("test");
        for (int i = 0; i < 5000; i++) logger.Info("a message that nobody reads yet");
        service.AddSource(new LogSource("melody.init", "", "init", 1), receiver);
        service.Start();
        Assert.IsTrue(service.WaitFor("nobody reads"));
        logger.Info("after the loss");
        Assert.IsTrue(service.WaitFor("after the loss"));
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        service.Stop();

        Assert.IsTrue(service.ReadLines().Any(static line => line.Contains("messages were lost: the log service was too slow", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void AStopReportsSuppressionEvenForAnOpenSource()
    {
        using var service = new Service();
        (OwnedFd writer, OwnedFd receiver) = UnixSocket.SocketPair().ThrowIfError("create a socket pair");
        using (writer)
        using (FdPin pin = writer.Pin())
        {
            service.AddSource(new LogSource("noisy", "", "noisy", 7), receiver);
            service.Start();
            using var log = new XenoAtom.Melody.Tests.TestLog();
            LogManager.GetLogger("test").Info("repeated");
            byte[] packet = [0, 0, 0, 0, .. SystemLog.GetRecentRecords()];
            for (int i = 0; i < RateLimit.MaxMessages; i++) Assert.IsTrue(UnixSocket.SendMsg(pin.Fd, packet).IsSuccess);
            // Even the loss header of a suppressed message must not generate a log row per packet.
            packet[0] = 1;
            for (int i = 0; i < 10; i++) Assert.IsTrue(UnixSocket.SendMsg(pin.Fd, packet).IsSuccess);
            service.Stop();
        }

        string[] lines = service.ReadLines();
        Assert.AreEqual(1, lines.Count(static line => line.Contains("10 messages were left out", StringComparison.Ordinal)));
        Assert.AreEqual(1, lines.Count(static line => line.Contains("10 messages were lost", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void AnInvalidMessageHarmsNoOtherSource()
    {
        using var service = new Service();
        (OwnedFd bad, OwnedFd badReceiver) = UnixSocket.SocketPair().ThrowIfError("create a socket pair");
        service.AddSource(new LogSource("bad", "", "bad", 66), badReceiver);
        LogServiceWriter writer = service.CreateWriter(out OwnedFd receiver);
        service.AddSource(new LogSource("good", "", "good", 7), receiver);
        service.Start();
        using (bad)
        using (FdPin pin = bad.Pin())
        {
            foreach (byte[] packet in (byte[][])[[1], [0, 0, 0, 0, 1, 2, 3], new byte[LogServiceProtocol.MaxPacketSize + 1]])
                Assert.IsTrue(UnixSocket.SendMsg(pin.Fd, packet).IsSuccess);
        }

        SystemLog.Stop(TimeSpan.FromSeconds(5));
        Assert.IsTrue(SystemLog.Start(TextWriter.Null, service: writer));
        LogManager.GetLogger("test").Info("still here");
        SystemLog.Stop(TimeSpan.FromSeconds(5));
        service.Stop();

        string[] lines = service.ReadLines();
        Assert.IsTrue(lines.Any(static line => line.EndsWith("still here", StringComparison.Ordinal)));
        Assert.AreEqual(1, lines.Count(static line => line.Contains("bad (66): The source sent a message that is not valid", StringComparison.Ordinal)));
    }

    /// <summary>A server on its own thread, with this test as System.</summary>
    private sealed class Service : IDisposable
    {
        private readonly string _directory;
        private readonly OwnedFd _control;
        private readonly OwnedFd _serviceControl;
        private Thread? _thread;
        private int _queries;

        internal Service()
        {
            if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
            _directory = Directory.CreateTempSubdirectory("melody-log-").FullName;
            (_control, _serviceControl) = UnixSocket.SocketPair().ThrowIfError("create a socket pair");
        }

        internal LogServiceWriter CreateWriter(out OwnedFd receiver)
        {
            (OwnedFd send, receiver) = UnixSocket.SocketPair().ThrowIfError("create a socket pair");
            return new LogServiceWriter(send);
        }

        internal void AddSource(LogSource source, OwnedFd receiver)
        {
            using (receiver)
            using (FdPin control = _control.Pin())
            using (FdPin socket = receiver.Pin())
            {
                Assert.IsTrue(UnixSocket.SendMsg(control.Fd, LogServiceProtocol.EncodeSource(source), [socket.Fd]).IsSuccess);
            }
        }

        internal void Start()
        {
            _thread = new Thread(() =>
            {
                using LogStore store = Open("boot-1");
                using var server = new LogServer(store, _serviceControl, kernelLog: null);
                server.Run();
            });
            _thread.Start();
        }

        internal bool WaitFor(string text)
        {
            using FdPin control = _control.Pin();
            byte[] buffer = new byte[LogServiceProtocol.MaxPacketSize];
            for (int attempt = 0; attempt < 100; attempt++)
            {
                int id = ++_queries;
                Assert.IsTrue(UnixSocket.SendMsg(control.Fd, LogServiceProtocol.EncodeQuery(new LogQuery(id, 0, false, 1000))).IsSuccess);
                bool found = false;
                while (true)
                {
                    using UnixRecvResult packet = UnixSocket.RecvMsg(control.Fd, buffer, maxFds: 0).ThrowIfError("receive the answer");
                    Assert.IsTrue(LogServiceProtocol.TryDecodeAnswer(buffer.AsSpan(0, packet.BytesReceived), id, out string part));
                    if (part.Length == 0) break;
                    found |= part.Contains(text, StringComparison.Ordinal);
                }

                if (found) return true;
                Thread.Sleep(20);
            }

            return false;
        }

        internal void Stop()
        {
            using (FdPin control = _control.Pin()) Assert.IsTrue(UnixSocket.SendMsg(control.Fd, [(byte)LogControl.Stop]).IsSuccess);
            WaitForEnd();
        }

        /// <summary>What the service sees when System crashes.</summary>
        internal void CloseControl() => _control.Dispose();

        internal void WaitForEnd() => Assert.IsTrue(_thread!.Join(TimeSpan.FromSeconds(10)), "The service did not stop.");

        internal string[] ReadLines()
        {
            using LogStore store = Open("boot-2");
            return [.. store.Query(new LogQuery(1, -1, false, 1000))];
        }

        public void Dispose()
        {
            _control.Dispose();
            _thread?.Join(TimeSpan.FromSeconds(10));
            _serviceControl.Dispose();
            Directory.Delete(_directory, recursive: true);
        }

        private LogStore Open(string bootId) => new(new LogStoreOptions(_directory, 16 * 1024 * 1024, bootId, "6.0"));
    }
}
