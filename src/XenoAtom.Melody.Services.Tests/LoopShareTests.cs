// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>Connections that share the turns of a loop, over real sockets.</summary>
[TestClass]
public sealed class LoopShareTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly List<OwnedFd> _peers = [];
    private readonly List<PacketTransport> _transports = [];
    private ServiceLoop _loop = null!;

    [TestInitialize]
    public void Start()
    {
        LinuxOnly.Require();
        _loop = ServiceLoop.Start("shares");
    }

    [TestCleanup]
    public async Task StopAsync()
    {
        if (_loop is null) return;
        foreach (OwnedFd peer in _peers) peer.Dispose();
        foreach (PacketTransport transport in _transports) await transport.DisposeAsync().AsTask().WaitAsync(s_timeout);
        _loop.Stop();
        await _loop.Ended.WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task ManyConnections_UseOneShareOfATurn()
    {
        var share = new LoopShare(_loop);
        var others = new LoopShare(_loop);
        var read = new List<(int Connection, int Number, long Turn)>();
        var tasks = new List<Task>();
        _loop.Send(_ =>
        {
            for (int i = 0; i <= 100; i++)
            {
                (OwnedFd peer, PacketTransport transport) = CreateConnection(i < 100 ? share : others);

                // Each packet of the 100 connections costs more than the share of a turn.
                tasks.Add(ReadAsync(transport, i, read, i < 100 ? 3 : 0));
                for (int number = 0; number < (i < 100 ? 3 : 20); number++) Send(peer, number);
            }
            ClosePeers();
        }, null);
        await Task.WhenAll(tasks).WaitAsync(s_timeout);

        Assert.HasCount(320, read);
        Assert.AreEqual(1, read.Where(static packet => packet.Connection < 100).GroupBy(static packet => packet.Turn).Max(static turn => turn.Count()));

        // The kernel reports 64 sockets at once, so the last one comes with the second turn at the latest.
        int first = read.FindIndex(static packet => packet.Connection == 100);
        Assert.IsInRange(0, 3, first);
    }

    [TestMethod]
    public async Task ManyCallersThatSendTooMuch_TakeTurnsAndDoNotMakeATurnLonger()
    {
        const int Callers = 4, Connections = 5, Packets = 5;
        var read = new List<(int Connection, int Number, long Turn)>();
        var tasks = new List<Task>();
        long sentInTurn = 0;
        _loop.Send(_ =>
        {
            for (int caller = 0; caller < Callers; caller++)
            {
                var share = new LoopShare(_loop);
                for (int i = 0; i < Connections; i++)
                {
                    (OwnedFd peer, PacketTransport transport) = CreateConnection(share);
                    for (int number = 0; number < Packets; number++) Send(peer, number);

                    // Each packet costs more than the share of a turn.
                    tasks.Add(ReadAsync(transport, caller, read, 3));
                }
            }

            // The one of a quiet caller comes while the others are at it.
            (OwnedFd quietPeer, PacketTransport quiet) = CreateConnection(new LoopShare(_loop));
            tasks.Add(ReadAsync(quiet, Callers, read));
            tasks.Add(SendLaterAsync(quietPeer));
        }, null);
        await Task.WhenAll(tasks).WaitAsync(s_timeout);

        // One packet in each turn for all of them, and each caller gets every fourth. The first turns can differ, until all wait. In the last ones, a caller can lose a turn with a look at a connection that has
        // nothing left, when the system takes the processor away at this moment.
        const int Total = Callers * Connections * Packets;
        (int Connection, int Number, long Turn)[] packets = [.. read.Where(static packet => packet.Connection < Callers).Skip(2 * Callers)];
        Assert.HasCount(Total - 2 * Callers, packets);
        Assert.HasCount(packets.Length, packets.DistinctBy(static packet => packet.Turn).ToArray());
        for (int i = 0; i < packets.Length - Connections * Callers; i += Callers) Assert.HasCount(Callers, packets.Skip(i).Take(Callers).DistinctBy(static packet => packet.Connection).ToArray());

        // In the turn in which it comes, or in the next one.
        Assert.IsInRange(sentInTurn, sentInTurn + 1, read.Single(static packet => packet.Connection == Callers).Turn);

        async Task SendLaterAsync(OwnedFd quietPeer)
        {
            while (read.Count < Total / 2) await Task.Yield();
            sentInTurn = _loop.Turn;
            Send(quietPeer, 0);
            while (read.Count <= Total) await Task.Yield();
            ClosePeers();
        }
    }

    [TestMethod]
    public async Task ManySocketsThatAreReadable_AreAllReportedInOneTurn()
    {
        const int Connections = 300;
        LoopShare share = new(_loop), quiet = new(_loop);
        var read = new List<(int Connection, int Number, long Turn)>();
        _loop.Send(_ =>
        {
            for (int i = 0; i <= Connections; i++) _ = ReadAsync(CreateConnection(i < Connections ? share : quiet).Transport, i, read);
        }, null);

        // The loop learns with the first rounds how many there are.
        const int Rounds = 4;
        for (int round = 0; round < Rounds; round++)
        {
            long sentInTurn = 0;
            _loop.Send(_ =>
            {
                foreach (OwnedFd peer in _peers) Send(peer, round);
                sentInTurn = _loop.Turn;
            }, null);

            // Until all are read and all connections wait for their socket again, and not for their turn.
            bool isReady = false;
            while (!isReady)
            {
                await Task.Delay(5);
                _loop.Send(_ => isReady = read.Count == (round + 1) * (Connections + 1) && !share.HasWaiting && !quiet.HasWaiting, null);
            }
            if (round == Rounds - 1) Assert.AreEqual(sentInTurn, read.Last(static packet => packet.Connection == Connections).Turn);
        }
    }

    [TestMethod]
    public async Task ManyConnectionsThatEndAtOnce_DoNotEndInOneTurn()
    {
        const int Connections = 300;
        var share = new LoopShare(_loop);
        var ended = new List<long>();
        var tasks = new List<Task>();
        _loop.Send(_ =>
        {
            for (int i = 0; i < Connections; i++) tasks.Add(WaitForEndAsync(CreateConnection(share).Transport));
        }, null);

        // All sockets are readable once, so that the loop learns how many there are.
        _loop.Send(_ =>
        {
            foreach (OwnedFd peer in _peers) Send(peer, 0);
        }, null);
        _loop.Send(_ => ClosePeers(), null);
        await Task.WhenAll(tasks).WaitAsync(s_timeout);
        Assert.HasCount(Connections, ended);
        Assert.IsLessThanOrEqualTo(64, ended.GroupBy(static turn => turn).Max(static turn => turn.Count()));

        async Task WaitForEndAsync(PacketTransport transport)
        {
            while (await transport.ReceiveAsync(1000, default).ConfigureAwait(false) is not null)
            {
            }
            ended.Add(_loop.Turn);
        }
    }

    /// <summary>A connection whose client has used up its share looks at its socket again in a later turn. Without a limit for these looks, a turn would do all of very many connections.</summary>
    [TestMethod]
    public async Task LookAtAnEmptySocket_CountsForTheShare()
    {
        await _loop.InvokeAsync(async () =>
        {
            var share = new LoopShare(_loop);
            (OwnedFd peer, PacketTransport transport) = CreateConnection(share);
            Send(peer, 0);
            Assert.IsNotNull(await transport.ReceiveAsync(1000, default));
            Thread.Sleep(3);
            Task<JsonRpcMessage?> receiving = transport.ReceiveAsync(1000, default).AsTask();
            for (long turn = _loop.Turn; _loop.Turn == turn;) await Task.Yield();

            // The first look of a turn comes in any case, and the next one only when time is left.
            Assert.IsTrue(share.HasWaiting);
            Assert.IsTrue(share.HasRest(LoopShare.MaxTime));
            share.RunNext();
            Assert.IsFalse(share.HasWaiting);
            Assert.IsFalse(receiving.IsCompleted);
            Assert.IsFalse(share.HasRest(LoopShare.MaxTime));
        }).WaitAsync(s_timeout);
    }

    /// <summary>A connection with too many open calls reads again when one of them ends. The others of its client that wait come first, or they would never read.</summary>
    [TestMethod]
    public async Task ConnectionThatReadsAgain_GoesBehindThoseThatWait()
    {
        const int Packets = 20;
        var share = new LoopShare(_loop);
        var read = new List<string>();
        await _loop.InvokeAsync(async () =>
        {
            (OwnedFd busyPeer, PacketTransport busy) = CreateConnection(share);
            (OwnedFd otherPeer, PacketTransport other) = CreateConnection(share);
            for (int number = 0; number < Packets; number++) Send(busyPeer, number);
            Send(otherPeer, 0);
            Task reading = Task.CompletedTask;
            for (int number = 0; number < Packets; number++)
            {
                Assert.IsNotNull(await busy.ReceiveAsync(1000, default));
                read.Add("busy");

                // This uses the whole share, so the other one waits.
                Thread.Sleep(1);
                if (number == 0) reading = ReadOtherAsync(other);
                for (long turn = _loop.Turn; _loop.Turn == turn;) await Task.Yield();
            }
            await reading;
        }).WaitAsync(s_timeout);
        Assert.AreEqual(1, read.IndexOf("other"));

        async Task ReadOtherAsync(PacketTransport other)
        {
            Assert.IsNotNull(await other.ReceiveAsync(1000, default));
            read.Add("other");
        }
    }

    [TestMethod]
    public async Task CallbackThatWaitsSinceAnEarlierTurn_IsNoticedAfterAFullTurn()
    {
        const int CallbacksOfATurn = 256;
        await _loop.InvokeAsync(async () =>
        {
            (OwnedFd peer, PacketTransport transport) = CreateConnection(new LoopShare(_loop));

            // Goes on when the kernel reports the socket, so the next turn begins with what is posted here.
            ValueTask<JsonRpcMessage?> receiving = transport.ReceiveAsync(1000, default);
            Send(peer, 0);
            Assert.IsNotNull(await receiving.ConfigureAwait(false));

            // Two full turns. The first callback posts one more, which still waits after them.
            bool hasRun = false;
            for (int i = 0; i < 2 * CallbacksOfATurn; i++)
            {
                int number = i;
                _loop.Post(_ =>
                {
                    if (number == 0) _loop.Post(_ => hasRun = true, null);
                    if (number == 2 * CallbacksOfATurn - 1) Send(peer, 1);
                }, null);
            }
            Assert.IsNotNull(await transport.ReceiveAsync(1000, default).ConfigureAwait(false));
            Assert.IsFalse(hasRun);
            Assert.IsTrue(_loop.IsBehind);
        }).WaitAsync(s_timeout);
    }

    /// <summary>While the loop is behind, a client waits for its turn after each packet, mostly with an empty socket. The loop looks at all of these in one turn, or each would hold up the next call of the others.</summary>
    [TestMethod]
    public async Task QuietCallers_DoNotWaitForEachOtherWhileTheLoopIsBehind()
    {
        const int Callers = 60;
        var shares = new List<LoopShare>();
        var read = new List<(int Connection, int Number, long Turn)>();
        bool isOver = false;
        long turns = 0;
        await _loop.InvokeAsync(async () =>
        {
            for (int i = 0; i < Callers; i++)
            {
                shares.Add(new LoopShare(_loop));
                (OwnedFd peer, PacketTransport transport) = CreateConnection(shares[i]);
                _ = ReadAsync(transport, i, read);
                Send(peer, 0);
            }

            // More callbacks than a turn runs, in each turn.
            for (int i = 0; i < 300; i++) _loop.Post(Repeat, null);
            while (read.Count < Callers) await Task.Yield();
            long last = _loop.Turn;
            while (shares.Exists(static share => share.HasWaiting)) await Task.Yield();
            turns = _loop.Turn - last;
            isOver = true;
        }).WaitAsync(s_timeout);

        // A few, because the time of a share limits this too.
        Assert.IsLessThan(Callers / 2, turns);

        void Repeat(object? state)
        {
            if (!isOver) _loop.Post(Repeat, null);
        }
    }

    [TestMethod]
    public async Task Packets_KeepTheirOrderAndNoneIsLost()
    {
        const int Connections = 20, Before = 200, After = 500;
        var share = new LoopShare(_loop);
        var read = new List<(int Connection, int Number, long Turn)>();
        var tasks = new List<Task>();
        _loop.Send(_ =>
        {
            for (int i = 0; i < Connections; i++)
            {
                (OwnedFd peer, PacketTransport transport) = CreateConnection(share);
                tasks.Add(ReadAsync(transport, i, read));
                for (int number = 0; number < Before; number++) Send(peer, number);
            }
        }, null);

        // The others arrive while the connections read, wait for their turn, or sleep.
        await Task.Run(() =>
        {
            for (int number = Before; number < Before + After; number++)
            {
                foreach (OwnedFd peer in _peers) Send(peer, number);
            }
            ClosePeers();
        }).WaitAsync(s_timeout);
        await Task.WhenAll(tasks).WaitAsync(s_timeout);

        for (int i = 0; i < Connections; i++) CollectionAssert.AreEqual(Enumerable.Range(0, Before + After).ToArray(), read.Where(packet => packet.Connection == i).Select(static packet => packet.Number).ToArray());

        // One after the other: none has read for the third time before all others have begun.
        int lastFirst = Enumerable.Range(0, Connections).Max(i => read.FindIndex(packet => packet.Connection == i));
        Assert.IsLessThan(read.FindIndex(static packet => packet.Number == 128), lastFirst);
    }

    /// <summary>What a call does after its first <c>await</c> is a callback. A client that calls faster than these run must not make those of all others wait behind an ever longer queue.</summary>
    [TestMethod]
    public async Task CallbacksOfEarlierPackets_RunBeforeMoreIsRead()
    {
        const int Packets = 600, CallbacksOfAPacket = 100;
        var share = new LoopShare(_loop);
        var tasks = new List<Task>();
        int waiting = 0, most = 0;
        _loop.Send(_ =>
        {
            for (int i = 0; i < 10; i++)
            {
                (OwnedFd peer, PacketTransport transport) = CreateConnection(share);
                for (int number = 0; number < Packets / 10; number++) Send(peer, number);
                tasks.Add(CallAsync(transport));
            }
            ClosePeers();
        }, null);
        await Task.WhenAll(tasks).WaitAsync(s_timeout);
        _loop.Send(_ => { }, null);

        // The packets of one turn, and those that are read one by one until their callbacks have run.
        Assert.IsLessThan(2 * 64 * CallbacksOfAPacket, most);

        async Task CallAsync(PacketTransport transport)
        {
            while (await transport.ReceiveAsync(1000, default).ConfigureAwait(false) is not null)
            {
                for (int i = 0; i < CallbacksOfAPacket; i++) _loop.Post(_ => waiting--, null);
                waiting += CallbacksOfAPacket;
                most = Math.Max(most, waiting);
            }
        }
    }

    /// <summary>A client can let answers wait on very many connections, and then read them all at once or close the connections. An answer that fails costs even more than one that is sent.</summary>
    [TestMethod]
    [DataRow(true, DisplayName = "The client reads")]
    [DataRow(false, DisplayName = "The client ends")]
    public async Task AnswersThatHaveWaitedForTheSocket_UseOneShareOfATurn(bool isRead)
    {
        const int Connections = 300;
        var sending = new List<Task>();
        await _loop.InvokeAsync(async () =>
        {
            var share = new LoopShare(_loop);
            for (int i = 0; i < Connections; i++) sending.Add(FillAsync(CreateConnection(share).Transport));
            if (isRead) _peers.ForEach(static peer => ReadAll(peer));
            else ClosePeers();

            int count = 0, most = 0;
            while (count < Connections)
            {
                for (long turn = _loop.Turn; _loop.Turn == turn;) await Task.Yield();
                int ended = sending.Count(static task => task.IsCompleted);
                most = Math.Max(most, ended - count);
                count = ended;
            }
            Assert.IsInRange(1, 64, most);
        }).WaitAsync(s_timeout);
        foreach (Task task in sending)
        {
            if (isRead) await task;
            else await AssertNotSentAsync(task);
        }
    }

    [TestMethod]
    public async Task AnswersThatWaitForTheSocket_KeepTheirOrderAndNoneIsLost()
    {
        const int Connections = 20, Answers = 2000;
        var share = new LoopShare(_loop);
        var tasks = new List<Task>();
        _loop.Send(_ =>
        {
            for (int i = 0; i < Connections; i++) tasks.Add(SendAllAsync(CreateConnection(share).Transport));
        }, null);

        // The sockets are full again and again while the client reads.
        var read = new List<int>[Connections];
        await Task.Run(() =>
        {
            for (int i = 0; i < Connections; i++) read[i] = [];
            while (read.Any(static numbers => numbers.Count < Answers))
            {
                for (int i = 0; i < Connections; i++) read[i].AddRange(ReadAll(_peers[i]));
            }
        }).WaitAsync(s_timeout);
        await Task.WhenAll(tasks).WaitAsync(s_timeout);
        foreach (List<int> numbers in read) CollectionAssert.AreEqual(Enumerable.Range(0, Answers).ToArray(), numbers);

        static async Task SendAllAsync(PacketTransport transport)
        {
            for (int number = 0; number < Answers; number++) await transport.SendAsync(new JsonRpcMessage(BitConverter.GetBytes(number)), default).ConfigureAwait(false);
        }
    }

    [TestMethod]
    public async Task LoopWithAUsedShare_SleepsWhenEverythingIsRead()
    {
        var share = new LoopShare(_loop);
        var read = new List<(int Connection, int Number, long Turn)>();
        _loop.Send(_ =>
        {
            for (int i = 0; i < 10; i++)
            {
                (OwnedFd peer, PacketTransport transport) = CreateConnection(share);
                _ = ReadAsync(transport, i, read);
                for (int number = 0; number < 100; number++) Send(peer, number);
            }
        }, null);
        int count = 0;
        while (count < 1000)
        {
            await Task.Delay(5);
            _loop.Send(_ => count = read.Count, null);
        }

        // The kernel can still report a socket that is empty now. After that, only this test wakes the loop.
        long before = 0, after = 0;
        for (int i = 0; i < 5; i++) _loop.Send(_ => before = _loop.Turn, null);
        await Task.Delay(100);
        _loop.Send(_ => after = _loop.Turn, null);
        Assert.IsLessThanOrEqualTo(3, after - before);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "On the loop")]
    [DataRow(false, DisplayName = "On another thread")]
    public async Task Dispose_WhileItWaitsForItsTurn_EndsTheReceive(bool isOnLoop)
    {
        await _loop.InvokeAsync(async () =>
        {
            (PacketTransport transport, Task<JsonRpcMessage?> receiving) = await UseShareAsync();
            Task closed = Task.CompletedTask;
            if (isOnLoop) closed = transport.DisposeAsync().AsTask();
            else Task.Run(() => { closed = transport.DisposeAsync().AsTask(); }).Wait(); // Before the loop can read the second packet.
            Assert.AreEqual(isOnLoop, receiving.IsCompleted);
            Assert.IsNull(await receiving);
            await closed;
        }).WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task EndOfTheLoop_WhileOneWaitsForItsTurn_EndsTheReceive()
    {
        for (int i = 0; i < 50; i++)
        {
            Task<JsonRpcMessage?> receiving = null!;
            Task closing = null!;
            await _loop.InvokeAsync(async () =>
            {
                (PacketTransport transport, receiving) = await UseShareAsync();
                _loop.Abort();

                // At the same time as the loop ends.
                closing = Task.Run(() => transport.DisposeAsync().AsTask());
            }).WaitAsync(s_timeout);
            Assert.IsNull(await receiving.WaitAsync(s_timeout));
            await closing.WaitAsync(s_timeout);
            await _loop.Ended.WaitAsync(s_timeout);
            _loop = ServiceLoop.Start("shares");
        }
    }

    [TestMethod]
    [DataRow(true, DisplayName = "On the loop")]
    [DataRow(false, DisplayName = "On another thread")]
    public async Task Dispose_WhileAnAnswerWaitsForItsTurn_EndsTheSend(bool isOnLoop)
    {
        await _loop.InvokeAsync(async () =>
        {
            (PacketTransport transport, Task sending) = await LetAnAnswerWaitForItsTurnAsync();
            Task closed = Task.CompletedTask;
            if (isOnLoop) closed = transport.DisposeAsync().AsTask();
            else Task.Run(() => { closed = transport.DisposeAsync().AsTask(); }).Wait(); // Before the loop can send it.
            Assert.AreEqual(isOnLoop, sending.IsCompleted);
            await AssertNotSentAsync(sending);
            await closed;
        }).WaitAsync(s_timeout);
    }

    [TestMethod]
    public async Task EndOfTheLoop_WhileAnAnswerWaitsForItsTurn_EndsTheSend()
    {
        for (int i = 0; i < 50; i++)
        {
            Task sending = null!, closing = null!;
            await _loop.InvokeAsync(async () =>
            {
                (PacketTransport transport, sending) = await LetAnAnswerWaitForItsTurnAsync();
                _loop.Abort();

                // At the same time as the loop ends.
                closing = Task.Run(() => transport.DisposeAsync().AsTask());
            }).WaitAsync(s_timeout);

            // It can still have left before the socket was closed.
            await Task.WhenAny(sending).WaitAsync(s_timeout);
            if (sending.IsFaulted) await AssertNotSentAsync(sending);
            await closing.WaitAsync(s_timeout);
            await _loop.Ended.WaitAsync(s_timeout);
            _loop = ServiceLoop.Start("shares");
        }
    }

    /// <summary>Lets an answer wait for a full socket, and then for its turn, because another connection of the client has used the share. On the loop.</summary>
    private async Task<(PacketTransport Transport, Task Sending)> LetAnAnswerWaitForItsTurnAsync()
    {
        var share = new LoopShare(_loop);
        (OwnedFd peer, PacketTransport transport) = CreateConnection(share);
        (OwnedFd busyPeer, PacketTransport busy) = CreateConnection(share);
        Task sending = FillAsync(transport);
        Send(busyPeer, 0);
        Assert.IsNotNull(await busy.ReceiveAsync(1000, default));
        Thread.Sleep(3);

        // The kernel reports the socket in this turn, and the next one begins with the code after the loop.
        ReadAll(peer);
        for (long turn = _loop.Turn; _loop.Turn == turn;) await Task.Yield();
        Assert.IsTrue(share.HasWaiting);
        Assert.IsFalse(sending.IsCompleted);
        return (transport, sending);
    }

    private static async Task AssertNotSentAsync(Task sending)
    {
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => sending.WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.Unavailable, exception.Code);
        Assert.IsFalse(exception.MayHaveRun);
    }

    /// <summary>Sends until the socket is full. The task ends when the first answer that had to wait is sent.</summary>
    private static Task FillAsync(PacketTransport transport)
    {
        while (true)
        {
            ValueTask sending = transport.SendAsync(new JsonRpcMessage(new byte[1000]), default);
            if (!sending.IsCompleted) return sending.AsTask();
            sending.GetAwaiter().GetResult();
        }
    }

    /// <summary>Reads all numbers that a socket has at the moment.</summary>
    private static List<int> ReadAll(OwnedFd peer)
    {
        var numbers = new List<int>();
        byte[] buffer = new byte[1000];
        using FdLease socket = peer.Borrow();
        while (true)
        {
            LinuxResult<UnixRecvResult> result = UnixSocket.ReceivePacket(socket.Fd, buffer, 0);
            if (result.IsError && result.Error == LinuxError.TryAgain) return numbers;
            Assert.IsGreaterThan(0, result.ThrowIfError("receive").BytesReceived, "The connection has ended.");
            numbers.Add(BitConverter.ToInt32(buffer));
        }
    }

    /// <summary>Uses the whole share of a turn with the first of two packets. On the loop.</summary>
    /// <returns>The transport, and the receive of the second packet, which waits for the next turn.</returns>
    private async Task<(PacketTransport Transport, Task<JsonRpcMessage?> Receiving)> UseShareAsync()
    {
        (OwnedFd peer, PacketTransport transport) = CreateConnection(new LoopShare(_loop));
        Send(peer, 0);
        Send(peer, 1);
        Assert.IsNotNull(await transport.ReceiveAsync(1000, default));
        Thread.Sleep(3);
        Task<JsonRpcMessage?> receiving = transport.ReceiveAsync(1000, default).AsTask();
        Assert.IsFalse(receiving.IsCompleted);
        return (transport, receiving);
    }

    /// <summary>Reads as a connection does, until the other side closes.</summary>
    private async Task ReadAsync(PacketTransport transport, int connection, List<(int Connection, int Number, long Turn)> read, int milliseconds = 0)
    {
        while (await transport.ReceiveAsync(1000, default).ConfigureAwait(false) is { } message)
        {
            read.Add((connection, BitConverter.ToInt32(message.Json.Span), _loop.Turn));
            if (milliseconds > 0) Thread.Sleep(milliseconds);
        }
    }

    private (OwnedFd Peer, PacketTransport Transport) CreateConnection(LoopShare share)
    {
        (OwnedFd peer, OwnedFd own) = UnixSocket.SocketPair().ThrowIfError("socketpair");
        var transport = new PacketTransport(share, own, maxAttachments: 0);
        _peers.Add(peer);
        _transports.Add(transport);
        return (peer, transport);
    }

    private void ClosePeers()
    {
        foreach (OwnedFd peer in _peers) peer.Dispose();
    }

    /// <summary>Sends a number. When the socket is full, it waits until the loop has read something.</summary>
    private static void Send(OwnedFd peer, int number)
    {
        using FdLease socket = peer.Borrow();
        UnixSocket.SendMsg(socket.Fd, BitConverter.GetBytes(number), []).ThrowIfError("send");
    }
}
