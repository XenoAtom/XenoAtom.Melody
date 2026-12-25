// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>What is between the PC and the machine. When the machine is reset, it forgets its connections and tells nobody: the PC sees their end only when it sends something.</summary>
internal sealed class Cable : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _end = new();
    private readonly int _machinePort;
    private readonly Task _accepting;
    private volatile CancellationTokenSource _untilReset = new();
    private int _begun, _ended;

    /// <summary>Connects a port of this computer with the machine.</summary>
    /// <param name="machinePort">The port of the machine.</param>
    internal Cable(int machinePort)
    {
        _machinePort = machinePort;
        _listener.Start();
        _accepting = AcceptAsync();
    }

    /// <summary>Gets the port for the PC.</summary>
    internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Gets or sets whether nothing passes any more, as when no computer has the address. Both sides see no end of their connections.</summary>
    internal bool IsSilent { get; set; }

    /// <summary>Ends all connections on the side of the machine, and none on the side of the PC.</summary>
    internal void ResetMachine() => Interlocked.Exchange(ref _untilReset, new CancellationTokenSource()).Cancel();

    /// <summary>Waits until the PC does not try to connect any more. A PC that has only got no answer in time tries again after a second at most.</summary>
    /// <param name="cancellationToken">Ends the waiting.</param>
    internal async Task WaitUntilGivenUpAsync(CancellationToken cancellationToken)
    {
        int begun;
        do
        {
            begun = Volatile.Read(ref _begun);
            await Task.Delay(1500, cancellationToken);
        }
        while (begun == 0 || begun != Volatile.Read(ref _begun) || begun != Volatile.Read(ref _ended));
    }

    private async Task AcceptAsync()
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                Socket pc = await _listener.AcceptSocketAsync(_end.Token);
                Interlocked.Increment(ref _begun);
                connections.Add(ConnectAsync(pc, _untilReset.Token));
            }
        }
        catch (OperationCanceledException)
        {
        }
        await Task.WhenAll(connections);
    }

    private async Task ConnectAsync(Socket pc, CancellationToken reset)
    {
        using (pc)
        {
            try
            {
                using (var machine = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
                using (var isEnding = CancellationTokenSource.CreateLinkedTokenSource(_end.Token, reset))
                {
                    await machine.ConnectAsync(IPAddress.Loopback, _machinePort, isEnding.Token);
                    Task toMachine = CopyAsync(pc, machine, isEnding.Token), toPc = CopyAsync(machine, pc, isEnding.Token);
                    await Task.WhenAny(toMachine, toPc);
                    if (!reset.IsCancellationRequested) await isEnding.CancelAsync();
                    await Task.WhenAll(toMachine, toPc).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
                // The machine that has started again does not know this connection, and says so to the first bytes.
                if (reset.IsCancellationRequested) await pc.ReceiveAsync(new byte[1], _end.Token);
            }
            catch (Exception exception) when (exception is SocketException or OperationCanceledException)
            {
            }
            pc.LingerState = new LingerOption(true, 0);
        }
        Interlocked.Increment(ref _ended);
    }

    private async Task CopyAsync(Socket from, Socket to, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[16 * 1024];
        while (await from.ReceiveAsync(buffer, cancellationToken) is > 0 and int count)
        {
            if (IsSilent) await Task.Delay(Timeout.Infinite, cancellationToken);
            for (int sent = 0; sent < count;) sent += await to.SendAsync(buffer.AsMemory(sent, count - sent), cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _end.CancelAsync();
        await _accepting;
        _listener.Dispose();
        _end.Dispose();
        _untilReset.Dispose();
    }
}
