// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests.Services;

/// <summary>A stream socket plays the port, because it behaves like one while both sides are there.</summary>
[TestClass]
public sealed class RpcPortTests
{
    [TestMethod]
    public void Connections_ShareThePort()
    {
        using var pc = new Pc();
        pc.Begin(1);
        pc.Send(RpcPortFrameKind.Open, 1, "sample.one 1");
        pc.Send(RpcPortFrameKind.Open, 2, "sample.two 3");
        (string firstName, OwnedFd first) = pc.TakeOpened();
        (string secondName, OwnedFd second) = pc.TakeOpened();
        Assert.AreEqual("sample.one 1", firstName);
        Assert.AreEqual("sample.two 3", secondName);

        using (first)
        using (second)
        {
            pc.Send(RpcPortFrameKind.Message, 2, "to two");
            pc.Send(RpcPortFrameKind.Message, 1, "to one");
            Assert.AreEqual("to one", Receive(first));
            Assert.AreEqual("to two", Receive(second));

            Send(second, "from two");
            Assert.AreEqual("Message 2 from two", pc.Receive());
            Send(first, "from one");
            Assert.AreEqual("Message 1 from one", pc.Receive());

            // Each side can end a connection, and the other ones go on.
            pc.Send(RpcPortFrameKind.Close, 1);
            Assert.AreEqual("", Receive(first));
            Send(second, "still here");
            Assert.AreEqual("Message 2 still here", pc.Receive());
        }
        Assert.AreEqual("Close 2 ", pc.Receive());
    }

    [TestMethod]
    public void NewSession_EndsAllConnections()
    {
        using var pc = new Pc();
        pc.Begin(1);
        pc.Send(RpcPortFrameKind.Open, 1, "sample.one 1");
        using OwnedFd socket = pc.TakeOpened().Socket;
        pc.Begin(2);
        Assert.AreEqual("", Receive(socket));
    }

    [TestMethod]
    public void ServiceThatDoesNotRead_LosesItsConnectionAndNoOther()
    {
        using var pc = new Pc();
        pc.Begin(1);
        pc.Send(RpcPortFrameKind.Open, 1, "sample.lazy 1");
        pc.Send(RpcPortFrameKind.Open, 2, "sample.other 1");
        using OwnedFd lazy = pc.TakeOpened().Socket;
        using OwnedFd other = pc.TakeOpened().Socket;

        // More than the socket and the queue of the port can hold.
        string message = new('x', 32 * 1024);
        for (int i = 0; i < 100; i++) pc.Send(RpcPortFrameKind.Message, 1, message);
        Assert.AreEqual("Close 1 ", pc.Receive());
        pc.Send(RpcPortFrameKind.Message, 2, "hello");
        Assert.AreEqual("hello", Receive(other));
    }

    [TestMethod]
    [DataRow("sample.one")]
    [DataRow("sample.one x")]
    [DataRow("sample.one -1")]
    [DataRow("")]
    [DataRow("a b c 1")]
    public void NameWithoutAVersion_IsRefused(string name)
    {
        using var pc = new Pc();
        pc.Begin(1);
        pc.Send(RpcPortFrameKind.Open, 1, name);
        Assert.AreEqual("Close 1 ", pc.Receive());
    }

    private static void Send(OwnedFd socket, string text)
    {
        using FdLease lease = socket.Borrow();
        UnixSocket.SendMsg(lease.Fd, Encoding.UTF8.GetBytes(text)).ThrowIfError("sendmsg");
    }

    private static string Receive(OwnedFd socket)
    {
        using FdLease lease = socket.Borrow();
        Assert.IsTrue(Poll.Wait([new PollFd(lease.Fd, PollEvents.In)], TimeSpan.FromSeconds(10)).ThrowIfError("poll") > 0, "Nothing came.");
        byte[] buffer = new byte[RpcPortReader.MaxContentSize];
        using UnixRecvResult message = UnixSocket.RecvMsg(lease.Fd, buffer, 0).ThrowIfError("recvmsg");
        return Encoding.UTF8.GetString(buffer, 0, message.BytesReceived);
    }

    /// <summary>The other side of the port.</summary>
    private sealed class Pc : IDisposable
    {
        private readonly RpcPort _port;
        private readonly OwnedFd _socket;
        private readonly RpcPortReader _reader = new();
        private readonly BlockingCollection<(string Name, OwnedFd Socket)> _opened = [];

        internal Pc()
        {
            if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Only on Linux.");
            (_socket, OwnedFd port) = UnixSocket.SocketPair(SocketType.Stream | SocketType.CloExec | SocketType.NonBlocking).ThrowIfError("socketpair");
            _port = RpcPort.Start(port, (contract, major, socket) => _opened.Add(($"{contract} {major}", socket)));

            // System says that it has just started.
            Assert.AreEqual("Session 0 ", Receive());
        }

        internal void Begin(uint session)
        {
            Send(RpcPortFrameKind.Session, session);
            Assert.AreEqual($"Session {session} ", Receive());
        }

        internal void Send(RpcPortFrameKind kind, uint number, string content = "")
        {
            ReadOnlySpan<byte> frame = RpcPortReader.Encode(kind, number, Encoding.UTF8.GetBytes(content));
            using FdLease socket = _socket.Borrow();
            while (!frame.IsEmpty)
            {
                LinuxResult<int> written = LinuxIO.Write(socket.Fd, frame);
                if (written.IsSuccess) frame = frame[written.Value..];
                else if (written.Error == LinuxError.TryAgain) Poll.Wait([new PollFd(socket.Fd, PollEvents.Out)], TimeSpan.FromSeconds(10)).ThrowIfError("poll");
                else throw new LinuxException(written.Error, "write");
            }
        }

        internal string Receive()
        {
            using FdLease socket = _socket.Borrow();
            RpcPortFrame frame;
            while (!_reader.TryRead(out frame))
            {
                Assert.IsTrue(Poll.Wait([new PollFd(socket.Fd, PollEvents.In)], TimeSpan.FromSeconds(10)).ThrowIfError("poll") > 0, "Nothing came.");
                int count = LinuxIO.Read(socket.Fd, _reader.GetFreeBuffer().Span).ThrowIfError("read");
                Assert.AreNotEqual(0, count, "The port was closed.");
                _reader.Advance(count);
            }
            return $"{frame.Kind} {frame.Number} {Encoding.UTF8.GetString(frame.Content.Span)}";
        }

        internal (string Name, OwnedFd Socket) TakeOpened() => _opened.TryTake(out (string, OwnedFd) opened, TimeSpan.FromSeconds(10)) ? opened : throw new AssertFailedException("Nothing was opened.");

        public void Dispose()
        {
            _port.Dispose();
            _socket.Dispose();
        }
    }
}
