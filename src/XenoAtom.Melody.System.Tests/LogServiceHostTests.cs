// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class LogServiceHostTests
{
    [TestInitialize]
    public void Initialize()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
    }

    [TestMethod]
    public void ADeadServiceDoesNotTakeTheLastMessagesWithIt()
    {
        using var host = new LogServiceHost();
        LogServiceHost.Source source = EndSource(host, 7, sent: true);
        Assert.IsFalse(source.Socket.IsClosed, "The service died before reading this packet.");
        using (FdPin pin = source.Socket.Pin())
        using (UnixRecvResult packet = UnixSocket.RecvMsg(pin.Fd, new byte[1], 0, MsgFlags.DontWait).ThrowIfError("read packet"))
        {
            Assert.AreEqual(1, packet.BytesReceived);
        }
        host.Poll();
        Assert.IsTrue(source.Socket.IsClosed, "No message left to hand to a new service.");
    }

    [TestMethod]
    public void AnUnavailableServiceDoesNotLeakOneSocketPerGeneration()
    {
        using var host = new LogServiceHost();
        LogServiceHost.Source[] sources = [.. Enumerable.Range(1, 50).Select(pid => EndSource(host, pid, sent: false))];
        Assert.IsTrue(sources[0].Socket.IsClosed);
        Assert.IsFalse(sources[^1].Socket.IsClosed);
        host.Stop();
        Assert.IsTrue(sources.All(static source => source.Socket.IsClosed));
    }

    [TestMethod]
    public void DisposeClosesTheSocketsWithoutAStop()
    {
        var host = new LogServiceHost();
        LogServiceHost.Source source = EndSource(host, 7, sent: true);
        LogServiceHost.Source? late;
        using (host.OpenSource(out late)) host.Dispose();
        Assert.IsTrue(source.Socket.IsClosed);
        Assert.IsNull(host.OpenSource(out _), "No process gets a socket that nobody reads.");
        host.Register(late!, new LogSource("late", "gen", "process", 8));
        Assert.IsTrue(late!.Socket.IsClosed);
        host.Stop();
    }

    [TestMethod]
    public void AServiceCannotFloodTheAnswerOrControlTheTerminal()
    {
        (OwnedFd client, OwnedFd service) = UnixSocket.SocketPair().ThrowIfError("create a control pair");
        using (client)
        using (service)
        using (FdPin control = client.Pin())
        using (FdPin peer = service.Pin())
        {
            var query = new LogQuery(9, 0, false, 1);
            byte[] answer = LogServiceProtocol.EncodeAnswer(query.Id, "\x1b[2J" + new string('x', 30_000));
            for (int i = 0; i < 3; i++)
                Assert.IsTrue(UnixSocket.SendMsg(peer.Fd, answer, flags: MsgFlags.DontWait).IsSuccess);
            Assert.IsTrue(UnixSocket.SendMsg(peer.Fd, LogServiceProtocol.EncodeAnswer(query.Id, ""), flags: MsgFlags.DontWait).IsSuccess);

            string text = LogServiceHost.Query(control.Fd, query);
            Assert.IsFalse(text.Contains('\x1b'));
            StringAssert.EndsWith(text, "(The log service did not finish its answer.)");
            Assert.IsLessThan(70_000, text.Length);
        }
    }

    private static LogServiceHost.Source EndSource(LogServiceHost host, int pid, bool sent)
    {
        LogServiceHost.Source? source;
        using (OwnedFd? writer = host.OpenSource(out source))
        {
            Assert.IsNotNull(writer);
            Assert.IsNotNull(source);
            host.Register(source, new LogSource("system", "", "system", pid));
            using FdPin pin = writer.Pin();
            Assert.IsTrue(UnixSocket.SendMsg(pin.Fd, [1]).IsSuccess);
            source.Sent = sent;
        }
        host.Close(source);
        return source;
    }

    [TestMethod]
    public void AnExistingLogDirectoryIsPrivate()
    {
        if (!OperatingSystem.IsLinux() || XenoAtom.Linux.Process.LinuxProcess.GetEuid() != 0)
        {
            Assert.Inconclusive("Requires Linux and root.");
            return;
        }
        string directory = Directory.CreateTempSubdirectory("melody-log-permissions-").FullName;
        try
        {
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            File.SetUnixFileMode(directory, owner | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            LogServiceHost.CreateDirectory(directory);
            Assert.AreEqual(owner, File.GetUnixFileMode(directory));
        }
        finally { Directory.Delete(directory); }
    }
}
