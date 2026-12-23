// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using SocketType = System.Net.Sockets.SocketType;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>Real sockets, so only on Linux. Each test also checks that no descriptor stays open.</summary>
[TestClass]
[DoNotParallelize]
public sealed class PacketTransportTests
{
    private const int MaxBytes = 64 * 1024;

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private ServiceLoop _loop = null!;
    private string[] _descriptors = [];

    [TestInitialize]
    public void Start()
    {
        LinuxOnly.Require();
        _loop = ServiceLoop.Start("packets");

        // The runtime opens some of its own with the first asynchronous work.
        _loop.Send(_ => { }, null);
        _descriptors = LinuxOnly.GetDescriptors();
    }

    [TestCleanup]
    public async Task StopAsync()
    {
        if (_loop is null) return;
        string[] left = [];
        for (int i = 0; i < 100; i++)
        {
            // What was posted last closes the last one.
            _loop.Send(_ => { }, null);
            left = [.. LinuxOnly.GetDescriptors().Except(_descriptors)];
            if (left.Length == 0) break;
            await Task.Delay(20);
        }
        _loop.Stop();
        await _loop.Ended.WaitAsync(s_timeout);
        Assert.IsEmpty(left, $"Still open: {string.Join(", ", left)}");
    }

    [TestMethod]
    public async Task Message_Of64KiB_Arrives()
    {
        (PacketTransport one, PacketTransport two) = CreatePair();
        byte[] json = new byte[MaxBytes];
        new Random(1).NextBytes(json);

        await one.SendAsync(new JsonRpcMessage(json, []), default);
        CollectionAssert.AreEqual(json, (await ReceiveAsync(two)).Json);
        await two.SendAsync(new JsonRpcMessage(json, []), default);
        CollectionAssert.AreEqual(json, (await ReceiveAsync(one)).Json);

        await one.DisposeAsync();
        await two.DisposeAsync();
    }

    [TestMethod]
    public async Task Message_LargerThanTheLimit_IsAnError()
    {
        (PacketTransport one, PacketTransport two) = CreatePair();
        await one.SendAsync(new JsonRpcMessage(new byte[2000], []), default);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await _loop.InvokeAsync(async () => await two.ReceiveAsync(1999, default)).WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, exception.Code);
        await one.DisposeAsync();
        await two.DisposeAsync();
    }

    [TestMethod]
    public async Task Descriptors_16WithOneMessage_Arrive()
    {
        (PacketTransport one, PacketTransport two) = CreatePair(maxAttachments: 16);
        OwnedFd[] sent = [.. Enumerable.Range(0, 16).Select(i => MemFd.Create(Encoding.UTF8.GetBytes($"file{i}")).ThrowIfError())];
        await one.SendAsync(new JsonRpcMessage("{}"u8.ToArray(), sent), default);

        // The transport has not taken them.
        foreach (OwnedFd descriptor in sent) descriptor.Dispose();

        (_, IDisposable[] received) = await ReceiveAsync(two);
        Assert.HasCount(16, received);
        for (int i = 0; i < 16; i++)
        {
            using var descriptor = (OwnedFd)received[i];
            StringAssert.Contains(File.ResolveLinkTarget($"/proc/self/fd/{descriptor.DangerousGetRawFd()}", false)!.Name, $"file{i}");
        }
        await one.DisposeAsync();
        await two.DisposeAsync();
    }

    /// <summary>The sender chooses the descriptor, and its last close can wait. Everything else on the loop must not wait with it.</summary>
    [TestMethod]
    [DataRow(2, DisplayName = "Message")]
    [DataRow(0, DisplayName = "Empty packet, the end of the connection")]
    [DataRow(MaxBytes + 1, DisplayName = "Packet that is too large")]
    public async Task Descriptor_WhoseCloseWaits_DoesNotStopTheLoop(int length)
    {
        (OwnedFd first, OwnedFd second) = UnixSocket.SocketPair().ThrowIfError();
        var transport = new PacketTransport(_loop, second, maxAttachments: 16);
        using Socket peer = CreateSlowSocket(out OwnedFd slow);
        Send();
        long started = Environment.TickCount64;
        await _loop.InvokeAsync(async () =>
        {
            try
            {
                if (await transport.ReceiveAsync(MaxBytes, default) is { } message) message.Attachments[0].Dispose();
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Exhausted)
            {
            }
        }).WaitAsync(s_timeout);
        Assert.IsLessThan(LingerSeconds * 1000 / 2, Environment.TickCount64 - started);
        await transport.DisposeAsync();

        // Then only the packet has the descriptor.
        void Send()
        {
            using (first)
            using (slow)
            using (FdLease socket = first.Borrow())
            using (FdLease descriptor = slow.Borrow())
            {
                UnixSocket.SendMsg(socket.Fd, new byte[length], [descriptor.Fd]).ThrowIfError();
            }
        }
    }

    private const int LingerSeconds = 10;

    /// <summary>Creates a TCP socket whose last close waits, because it still has to send something that the other side does not read.</summary>
    private static Socket CreateSlowSocket(out OwnedFd slow)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        var sender = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { LingerState = new LingerOption(true, LingerSeconds) };
        sender.Connect(listener.LocalEndPoint!);
        Socket peer = listener.Accept();
        sender.Blocking = false;
        while (sender.Send(new byte[64 * 1024], SocketFlags.None, out SocketError error) > 0 && error == SocketError.Success)
        {
        }

        // .NET would end the connection before it closes the socket.
        slow = new OwnedFd((int)sender.Handle);
        sender.SafeHandle.SetHandleAsInvalid();
        return peer;
    }

    [TestMethod]
    public async Task Descriptors_ForASideThatAllowsNone_AreRefused()
    {
        (OwnedFd first, OwnedFd second) = UnixSocket.SocketPair().ThrowIfError();
        var one = new PacketTransport(_loop, first, maxAttachments: 16);
        var two = new PacketTransport(_loop, second);
        using (FdLease lease = first.Borrow())
        {
            if (UnixSocket.SetPassRights(lease.Fd, isAllowed: true).IsError) Assert.Inconclusive("Needs Linux 6.16.");
        }

        using OwnedFd file = MemFd.Create("file"u8).ThrowIfError();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await one.SendAsync(new JsonRpcMessage("{}"u8.ToArray(), [file]), default));
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
        Assert.IsFalse(exception.MayHaveRun);
        await one.DisposeAsync();
        await two.DisposeAsync();
    }

    [TestMethod]
    public async Task CancelledCall_WhoseDescriptorIsClosed_StillLeavesWithIt()
    {
        string text = new('x', 60_000);
        int room = await CountPacketsAsync(text.Length);
        var service = new Files();
        (JsonRpcConnection client, JsonRpcConnection server) = Connect<IFiles>(service);
        client.Start();
        IFiles files = client.GetClient<IFiles>();

        // The other side does not read yet. The last call does not fit anymore, so it waits in the transport.
        Task<string>[] calls = [.. Enumerable.Range(0, room).Select(_ => files.EchoAsync(text))];
        using var cancellation = new CancellationTokenSource();
        OwnedFd file = Files.Create("mine");
        Task<string> cancelled = files.GetNameAsync(text, file, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => cancelled.WaitAsync(s_timeout));
        file.Dispose();

        server.Start();
        foreach (Task<string> call in calls) Assert.AreEqual(text, await call.WaitAsync(s_timeout));
        Assert.AreEqual("next", await files.EchoAsync("next").WaitAsync(s_timeout));
        Assert.HasCount(1, service.Names);
        StringAssert.Contains(service.Names[0], "mine");
        await client.CloseAsync();
        await server.CloseAsync();
    }

    [TestMethod]
    public async Task ClosedDescriptor_FailsOnlyItsCall()
    {
        (JsonRpcConnection client, JsonRpcConnection server) = Connect<IFiles>(new Files());
        client.Start();
        server.Start();
        IFiles files = client.GetClient<IFiles>();

        OwnedFd closed = Files.Create("closed");
        closed.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => files.GetNameAsync("", closed).WaitAsync(s_timeout));
        Assert.AreEqual("next", await files.EchoAsync("next").WaitAsync(s_timeout));

        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => files.OpenAsync("closed", isClosed: true).WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.InternalError, exception.Code);
        using (OwnedFd open = await files.OpenAsync("open", isClosed: false).WaitAsync(s_timeout)) StringAssert.Contains(Files.GetName(open), "open");
        await client.CloseAsync();
        await server.CloseAsync();
    }

    [TestMethod]
    public async Task ExpensiveMessages_LeaveTheLoopToOthers()
    {
        (PacketTransport one, PacketTransport two) = CreatePair();
        const int Count = 50;
        for (int i = 0; i < Count; i++) await one.SendAsync(new JsonRpcMessage("1"u8.ToArray(), []), default);

        // Each one costs the reader 5 ms. The other side chooses what it sends, and must not choose when the timers of this one fire.
        int received = 0, receivedBefore = -1;
        await _loop.InvokeAsync(async () =>
        {
            Task reading = ReadAsync();
            _loop.Post(_ => receivedBefore = received, null);
            await reading;
        }).WaitAsync(s_timeout);
        Assert.AreEqual(Count, received);
        Assert.IsLessThan(Count / 2, receivedBefore);
        await one.DisposeAsync();
        await two.DisposeAsync();

        async Task ReadAsync()
        {
            while (received < Count && await two.ReceiveAsync(MaxBytes, default) is not null)
            {
                received++;
                Thread.Sleep(5);
            }
        }
    }

    [TestMethod]
    public async Task DescriptorWithOthersInIt_DoesNotEndTheConnection()
    {
        // A socket in a socket, and so on. The kernel once refused to send such a descriptor, and the one who passes it on cannot know what is in it.
        (PacketTransport one, PacketTransport two) = CreatePair(maxAttachments: 1);
        var sockets = new List<OwnedFd>();
        for (int i = 0; i < 12; i++)
        {
            (OwnedFd first, OwnedFd second) = UnixSocket.SocketPair().ThrowIfError("socketpair");
            if (i > 0) Send(first, sockets[^1]);
            sockets.AddRange([first, second]);
        }
        await one.SendAsync(new JsonRpcMessage("1"u8.ToArray(), [sockets[^1]]), default);
        (_, IDisposable[] attachments) = await ReceiveAsync(two);
        attachments.Single().Dispose();
        foreach (OwnedFd socket in sockets) socket.Dispose();
        await one.DisposeAsync();
        await two.DisposeAsync();

        static void Send(OwnedFd socket, OwnedFd attachment)
        {
            using FdLease lease = socket.Borrow();
            using FdLease other = attachment.Borrow();
            UnixSocket.SendMsg(lease.Fd, "1"u8, [other.Fd]).ThrowIfError("send");
        }
    }

    [TestMethod]
    public async Task FullSocket_MakesTheSenderWait()
    {
        (PacketTransport one, PacketTransport two) = CreatePair();
        byte[] json = new byte[MaxBytes];
        int count = 0;
        ValueTask waiting;
        while (true)
        {
            BitConverter.TryWriteBytes(json, count);
            waiting = one.SendAsync(new JsonRpcMessage(json, []), default);
            if (!waiting.IsCompleted) break;
            await waiting;
            count++;
        }
        Assert.IsGreaterThan(0, count);
        await Task.Delay(50);
        Assert.IsFalse(waiting.IsCompleted);

        for (int i = 0; i <= count; i++) Assert.AreEqual(i, BitConverter.ToInt32((await ReceiveAsync(two)).Json));
        await waiting.AsTask().WaitAsync(s_timeout);

        await one.DisposeAsync();
        await two.DisposeAsync();
    }

    [TestMethod]
    [DataRow("token")]
    [DataRow("dispose")]
    [DataRow("other side")]
    public async Task FullSocket_TheWaitEnds(string reason)
    {
        (PacketTransport one, PacketTransport two) = CreatePair();
        using var cancellation = new CancellationTokenSource();
        ValueTask waiting;
        do waiting = one.SendAsync(new JsonRpcMessage(new byte[MaxBytes], []), cancellation.Token);
        while (waiting.IsCompleted);
        await Task.Delay(20);

        switch (reason)
        {
            case "token":
                await cancellation.CancelAsync();
                await Assert.ThrowsAsync<OperationCanceledException>(() => waiting.AsTask().WaitAsync(s_timeout));
                break;
            default:
                await (reason == "dispose" ? one : two).DisposeAsync();
                JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => waiting.AsTask().WaitAsync(s_timeout));
                Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
                Assert.IsFalse(exception.MayHaveRun);
                break;
        }
        await one.DisposeAsync();
        await two.DisposeAsync();
    }

    [TestMethod]
    public async Task ClosedPeer_ItsMessagesStillArrive()
    {
        (PacketTransport one, PacketTransport two) = CreatePair();

        // The packet that nobody reads makes the kernel report ECONNRESET, before the two that are still there.
        await one.SendAsync(new JsonRpcMessage("0"u8.ToArray(), []), default);
        await two.SendAsync(new JsonRpcMessage("1"u8.ToArray(), []), default);
        await two.SendAsync(new JsonRpcMessage("2"u8.ToArray(), []), default);
        await two.DisposeAsync();

        for (int i = 0; i < 2; i++)
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await one.SendAsync(new JsonRpcMessage("3"u8.ToArray(), []), default));
            Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
            Assert.IsFalse(exception.MayHaveRun);
        }
        Assert.AreEqual("1", Encoding.UTF8.GetString((await ReceiveAsync(one)).Json));
        Assert.AreEqual("2", Encoding.UTF8.GetString((await ReceiveAsync(one)).Json));
        Assert.IsNull(await TryReceiveAsync(one));
        await one.DisposeAsync();
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Receive_GoesOnOnTheLoop(bool beginsOnLoop)
    {
        (PacketTransport one, PacketTransport two) = CreatePair();
        var goesOnOnLoop = new List<bool>();
        async Task ReadAsync()
        {
            while (await two.ReceiveAsync(MaxBytes, default).ConfigureAwait(false) is not null) goesOnOnLoop.Add(_loop.IsCurrent);
        }

        // As the connection does. With a detour over the thread pool, each message would need two more changes of the thread.
        Task reading = beginsOnLoop ? _loop.InvokeAsync(ReadAsync) : Task.Run(ReadAsync);
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(10);
            await one.SendAsync(new JsonRpcMessage("1"u8.ToArray(), []), default);
        }
        await one.DisposeAsync();
        await reading.WaitAsync(s_timeout);
        await two.DisposeAsync();
        Assert.HasCount(10, goesOnOnLoop);
        Assert.DoesNotContain(false, goesOnOnLoop);
    }

    [TestMethod]
    public async Task Dispose_EndsAReceiveThatWaits()
    {
        (PacketTransport one, PacketTransport two) = CreatePair();
        Task<(byte[] Json, IDisposable[] Attachments)?> receiving = TryReceiveAsync(one);
        await Task.Delay(20);
        Assert.IsFalse(receiving.IsCompleted);
        await one.DisposeAsync();
        Assert.IsNull(await receiving.WaitAsync(s_timeout));
        await two.DisposeAsync();
    }

    [TestMethod]
    public async Task EndOfTheLoop_EndsEverythingThatWaits()
    {
        ServiceLoop loop = ServiceLoop.Start("short");
        (PacketTransport one, PacketTransport two) = CreatePair(loop, maxAttachments: 1);
        while (one.SendAsync(new JsonRpcMessage(new byte[MaxBytes], []), default) is { IsCompleted: true } sent) await sent;
        OwnedFd file = Files.Create("sent");
        Task sending = Task.CompletedTask, closing = Task.CompletedTask;
        Task<JsonRpcMessage?> receiving = Task.FromResult<JsonRpcMessage?>(null);

        // From another thread, after the loop was told to end, and before it has ended.
        await loop.InvokeAsync(() =>
        {
            loop.Stop();
            Task.Run(() =>
            {
                sending = one.SendAsync(new JsonRpcMessage("1"u8.ToArray(), [file]), default).AsTask();
                receiving = one.ReceiveAsync(MaxBytes, default).AsTask();
                closing = two.DisposeAsync().AsTask();
            }).Wait();
            return Task.CompletedTask;
        });

        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => sending.WaitAsync(s_timeout));
        Assert.IsFalse(exception.MayHaveRun);
        Assert.IsNull(await receiving.WaitAsync(s_timeout));
        await closing.WaitAsync(s_timeout);

        // The same after the end. The cleanup finds what is still open.
        await loop.Ended.WaitAsync(s_timeout);
        Assert.IsNull(await one.ReceiveAsync(MaxBytes, default).AsTask().WaitAsync(s_timeout));
        await one.DisposeAsync().AsTask().WaitAsync(s_timeout);
        file.Dispose();
    }

    [TestMethod]
    public async Task Wait_ForNothingIsAnError()
    {
        (OwnedFd one, OwnedFd two) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        using (one)
        using (two)
        {
            await _loop.InvokeAsync(() =>
            {
                using LoopWatch watch = _loop.Watch(one);
                Assert.ThrowsExactly<ArgumentException>(() => { _ = watch.WaitAsync(EpollEvents.None); });
                return Task.CompletedTask;
            }).WaitAsync(s_timeout);
        }
    }

    [TestMethod]
    public async Task RefusedConnection_GivesItsReason()
    {
        for (int i = 0; i < 50; i++)
        {
            (PacketTransport one, PacketTransport two) = CreatePair();
            await using var client = new JsonRpcConnection(one);
            client.Start();

            // It waits in the socket. The other side refuses without reading it.
            Task<string> call = client.GetClient<IEcho>().EchoAsync("hello");
            var other = new JsonRpcConnection(two);
            await other.CloseAsync(new JsonRpcException(JsonRpcErrorCodes.Denied, "Not for you.") { Permission = "test.echo/use" });

            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => call.WaitAsync(s_timeout));
            Assert.AreEqual(JsonRpcErrorCodes.Denied, exception.Code);
            Assert.AreEqual("Not for you.", exception.Message);
            Assert.AreEqual("test.echo/use", exception.Permission);
            Assert.IsFalse(exception.MayHaveRun);
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(200)]
    public async Task ServiceThatCloses_LosesNoCallAndRunsNoneTwice(int count)
    {
        for (int round = 0; round < 20; round++)
        {
            var provider = new RestartingProvider(_loop);
            IEcho echo = JsonRpcContract<IEcho>.Info.CreateClient(provider);
            Task<string>[] calls = [.. Enumerable.Range(0, count).Select(i => echo.EchoAsync($"{i}"))];
            await provider.RestartAsync();

            int lost = 0;
            for (int i = 0; i < count; i++)
            {
                try
                {
                    Assert.AreEqual($"{i}", await calls[i].WaitAsync(s_timeout));
                }
                catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Unavailable)
                {
                    // Only one that has started, and whose answer did not come before the end.
                    Assert.IsTrue(exception.MayHaveRun);
                    lost++;
                }
            }

            string[] received = provider.GetReceived();
            CollectionAssert.AllItemsAreUnique(received);
            Assert.HasCount(count, received);
            Assert.AreEqual(0, lost, "The service answers before it closes.");
            await provider.CloseAsync();
        }
    }

    [TestMethod]
    public async Task ServiceThatCloses_ARunningCallTellsThatItMayHaveRun()
    {
        var provider = new RestartingProvider(_loop);
        IEcho echo = JsonRpcContract<IEcho>.Info.CreateClient(provider);
        Task<string> call = echo.WaitAsync("long");
        await provider.Service.WaitStarted.Task.WaitAsync(s_timeout);
        await provider.RestartAsync();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => call.WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
        Assert.IsTrue(exception.MayHaveRun);
        Assert.AreEqual("again", await echo.EchoAsync("again").WaitAsync(s_timeout));
        await provider.CloseAsync();
    }

    /// <summary>Connects a client with a service. Neither side has started.</summary>
    private (JsonRpcConnection Client, JsonRpcConnection Server) Connect<T>(T service) where T : class
    {
        (PacketTransport one, PacketTransport two) = CreatePair(maxAttachments: 16);
        var server = new JsonRpcConnection(two, new JsonRpcOptions { Context = _loop });
        server.Serve(service);
        return (new JsonRpcConnection(one), server);
    }

    /// <summary>Counts how many packets of a size fit into a socket that nobody reads.</summary>
    private async Task<int> CountPacketsAsync(int size)
    {
        (PacketTransport one, PacketTransport two) = CreatePair();
        int count = 0;
        ValueTask waiting;
        while ((waiting = one.SendAsync(new JsonRpcMessage(new byte[size], []), default)).IsCompleted)
        {
            await waiting;
            count++;
        }
        await one.DisposeAsync();
        await two.DisposeAsync();
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => waiting.AsTask().WaitAsync(s_timeout));
        return count;
    }

    private (PacketTransport One, PacketTransport Two) CreatePair(int maxAttachments = 0) => CreatePair(_loop, maxAttachments);

    private static (PacketTransport One, PacketTransport Two) CreatePair(ServiceLoop loop, int maxAttachments = 0)
    {
        (OwnedFd one, OwnedFd two) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        return (new PacketTransport(loop, one, maxAttachments), new PacketTransport(loop, two, maxAttachments));
    }

    private async Task<(byte[] Json, IDisposable[] Attachments)> ReceiveAsync(PacketTransport transport) =>
        await TryReceiveAsync(transport) ?? throw new AssertFailedException("The connection has ended.");

    /// <summary>Receives on the loop, as a connection does, and copies the message before the next one overwrites it.</summary>
    private async Task<(byte[] Json, IDisposable[] Attachments)?> TryReceiveAsync(PacketTransport transport)
    {
        (byte[], IDisposable[])? result = null;
        await _loop.InvokeAsync(async () =>
        {
            if (await transport.ReceiveAsync(MaxBytes, default) is { } message) result = (message.Json.ToArray(), [.. message.Attachments]);
        }).WaitAsync(s_timeout);
        return result;
    }

    /// <summary>Connects a client with a service on the same loop, and replaces the service.</summary>
    private sealed class RestartingProvider(ServiceLoop loop) : IJsonRpcConnectionProvider
    {
        private readonly Lock _gate = new();
        private readonly List<Echo> _services = [];
        private JsonRpcConnection? _client;
        private JsonRpcConnection? _server;

        internal Echo Service => _services[^1];

        public JsonRpcConnection GetConnection()
        {
            lock (_gate)
            {
                if (_client is { Closed.IsCancellationRequested: false }) return _client;
                (PacketTransport one, PacketTransport two) = CreatePair(loop);
                _client = new JsonRpcConnection(one);
                _server = new JsonRpcConnection(two, new JsonRpcOptions { Context = loop });
                _services.Add(new Echo());
                _server.Serve<IEcho>(Service);
                _client.Start();
                _server.Start();
                return _client;
            }
        }

        /// <summary>Closes the service as a planned restart does: on its loop, so that no method is in the middle of its work.</summary>
        internal Task RestartAsync() => loop.InvokeAsync(() =>
        {
            JsonRpcConnection? server;
            lock (_gate) server = _server;
            return server!.CloseAsync().AsTask();
        }).WaitAsync(s_timeout);

        internal string[] GetReceived()
        {
            string[] received = [];
            loop.Send(_ => received = [.. _services.SelectMany(service => service.Received)], null);
            return received;
        }

        internal async Task CloseAsync()
        {
            await _client!.CloseAsync();
            await _server!.CloseAsync();
        }
    }
}
