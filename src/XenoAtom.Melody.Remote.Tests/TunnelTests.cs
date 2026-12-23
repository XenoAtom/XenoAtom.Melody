// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.DevlinkService;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The PC connects with the process of a service, over the real way with TLS, and with a socket of this computer in place of the service.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class TunnelTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private static readonly TunnelRequest s_request = new(TunnelKind.HotReload, "test.sample");

    [TestMethod]
    public async Task Bytes_ArriveAsTheyWere_InBothDirections()
    {
        const int Length = 100_000_000;
        (PairedMachine machine, FakeDeploy deploy, Socket service) = await StartAsync();
        await using PairedMachine disposesMachine = machine;
        using Socket disposesService = service;
        await using Stream pc = await machine.Device.OpenTunnelAsync(s_request);
        Assert.AreEqual(s_request, deploy.Tunnels.Single());

        long start = Stopwatch.GetTimestamp();
        await using var stream = new NetworkStream(service);
        await Task.WhenAll(WriteAsync(pc, 1), WriteAsync(stream, 2), ReadAsync(pc, 2), ReadAsync(stream, 1)).WaitAsync(s_timeout);
        Console.WriteLine($"{Length / 1_000_000} MB in both directions at the same time: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms");

        static async Task WriteAsync(Stream stream, int seed)
        {
            byte[] block = new byte[100_000];
            for (int position = 0; position < Length; position += block.Length)
            {
                BitConverter.TryWriteBytes(block, position + seed);
                block.AsSpan(4).Fill((byte)(position / block.Length + seed));
                await stream.WriteAsync(block);
            }
        }

        static async Task ReadAsync(Stream stream, int seed)
        {
            byte[] block = new byte[100_000];
            for (int position = 0; position < Length; position += block.Length)
            {
                await stream.ReadExactlyAsync(block);
                Assert.AreEqual(position + seed, BitConverter.ToInt32(block));
                Assert.IsFalse(block.AsSpan(4).ContainsAnyExcept((byte)(position / block.Length + seed)));
            }
        }
    }

    [TestMethod]
    public async Task TheEndOfTheService_ComesAfterItsLastBytes()
    {
        (PairedMachine machine, _, Socket service) = await StartAsync();
        await using PairedMachine disposesMachine = machine;
        await using Stream pc = await machine.Device.OpenTunnelAsync(s_request);
        byte[] last = new byte[3_000_000];
        Random.Shared.NextBytes(last);
        Task sending = SendAsync();
        await Task.Delay(100); // The PC reads late.
        var received = new MemoryStream();
        await pc.CopyToAsync(received).WaitAsync(s_timeout);
        CollectionAssert.AreEqual(last, received.ToArray());
        await sending;
        await pc.DisposeAsync();
        await UntilAsync(() => machine.Server.Tunnels.OpenCount == 0);

        async Task SendAsync()
        {
            using (service) await service.SendAsync(last);
        }
    }

    [TestMethod]
    public async Task TheEndOfThePC_ComesAfterItsLastBytes()
    {
        (PairedMachine machine, _, Socket service) = await StartAsync();
        await using PairedMachine disposesMachine = machine;
        using Socket disposesService = service;
        await using (Stream pc = await machine.Device.OpenTunnelAsync(s_request)) await pc.WriteAsync("the last words"u8.ToArray());
        await using var stream = new NetworkStream(service);
        Assert.AreEqual("the last words", await new StreamReader(stream).ReadToEndAsync().WaitAsync(s_timeout));
        await UntilAsync(() => machine.Server.Tunnels.OpenCount == 0);
    }

    [TestMethod]
    public async Task APCThatStopsToWait_LeavesNothing()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new FakeDeploy());
        var deploy = (FakeDeploy)machine.Provided[0];
        var called = new TaskCompletionSource();
        var ended = new TaskCompletionSource();
        deploy.OpenTunnel = async (_, cancellationToken) =>
        {
            called.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                ended.SetResult();
            }
            return null!;
        };
        using var cancellation = new CancellationTokenSource();
        Task<Stream> tunnel = machine.Device.OpenTunnelAsync(s_request, cancellation.Token);
        await called.Task.WaitAsync(s_timeout);
        Assert.IsFalse(tunnel.IsCompleted);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => tunnel);
        await ended.Task.WaitAsync(s_timeout);
        await UntilAsync(() => machine.Server.Tunnels.OpenCount == 0);
    }

    [TestMethod]
    public async Task ARefusal_HasItsCodeAndItsText()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new FakeDeploy());
        var deploy = (FakeDeploy)machine.Provided[0];
        string text = $"test.sample runs without diagnostics. {new string('x', 1000)}"; // Too long for the end of a WebSocket.
        deploy.OpenTunnel = (_, _) => throw new JsonRpcException(DeployErrorCodes.NoDiagnostics, text);
        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.OpenTunnelAsync(new TunnelRequest(TunnelKind.Diagnostics, "test.sample")));
        Assert.AreEqual((DeployErrorCodes.NoDiagnostics, text), (error.Code, error.Message));
        await UntilAsync(() => machine.Server.Tunnels.OpenCount == 0);

        // A PC with a newer Melody can ask for something that this one does not know.
        error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.OpenTunnelAsync(new TunnelRequest((TunnelKind)99, "test.sample")));
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, error.Code);
        Assert.HasCount(1, deploy.Tunnels);
    }

    [TestMethod]
    public async Task AMachineWithoutDeployments_HasNoTunnels()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.OpenTunnelAsync(s_request));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, error.Code);
    }

    [TestMethod]
    public async Task TooManyTunnels_AreAnErrorThatTellsIt()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new FakeDeploy());
        var deploy = (FakeDeploy)machine.Provided[0];
        deploy.OpenTunnel = static async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return null!;
        };
        using var cancellation = new CancellationTokenSource();
        Task<Stream>[] tunnels = [.. Enumerable.Range(0, TunnelServer.MaxOpen).Select(_ => machine.Device.OpenTunnelAsync(s_request, cancellation.Token))];
        await UntilAsync(() => machine.Server.Tunnels.OpenCount == TunnelServer.MaxOpen);
        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Device.OpenTunnelAsync(s_request));
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, error.Code);
        Assert.Contains($"{TunnelServer.MaxOpen} open tunnels", error.Message);
        await cancellation.CancelAsync();
        foreach (Task<Stream> tunnel in tunnels) await Assert.ThrowsAsync<OperationCanceledException>(() => tunnel);
        await UntilAsync(() => machine.Server.Tunnels.OpenCount == 0);
    }

    [TestMethod]
    public async Task OnlyThePairedPC_GetsATunnel()
    {
        if (PairedMachine.Protocol != SslProtocols.Tls13) Assert.Inconclusive("Needs a server for TLS 1.3, which .NET does not have on macOS: TLS 1.2 refuses a client in another way.");
        (PairedMachine machine, FakeDeploy deploy, Socket service) = await StartAsync();
        await using PairedMachine disposesMachine = machine;
        using Socket disposesService = service;
        using PcKey stranger = PcKey.LoadOrCreate(Path.Combine(machine.Folder, "stranger"));
        await using var device = new MelodyDevice(machine.Known, stranger);
        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.OpenTunnelAsync(s_request));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, error.Code);
        Assert.HasCount(0, deploy.Tunnels);
    }

    [TestMethod]
    public async Task TheEndOfDevlink_EndsTheTunnel()
    {
        (PairedMachine machine, _, Socket service) = await StartAsync();
        await using PairedMachine disposesMachine = machine;
        using Socket disposesService = service;
        await using Stream pc = await machine.Device.OpenTunnelAsync(s_request);
        Task<int> reading = pc.ReadAsync(new byte[10]).AsTask();
        await machine.Machine.StopAsync();
        Assert.AreEqual(0, await reading.WaitAsync(s_timeout));
        Assert.AreEqual(0, await service.ReceiveAsync(new byte[10].AsMemory()).AsTask().WaitAsync(s_timeout));
        Assert.AreEqual(0, machine.Server.Tunnels.OpenCount);
    }

    /// <summary>Starts a machine with a service that has one connection.</summary>
    /// <returns>The machine, its deployments, and the side of the service.</returns>
    private static async Task<(PairedMachine Machine, FakeDeploy Deploy, Socket Service)> StartAsync()
    {
        var deploy = new FakeDeploy();
        PairedMachine machine = await PairedMachine.StartAsync(provide: deploy);
        (Socket service, Socket own) = await PairedMachine.CreateSocketPairAsync();
        deploy.OpenTunnel = (_, _) => Task.FromResult(PairedMachine.CreateDescriptor(own));
        return (machine, deploy, service);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.IsLessThan(s_timeout, Stopwatch.GetElapsedTime(start));
            await Task.Delay(10);
        }
    }
}
