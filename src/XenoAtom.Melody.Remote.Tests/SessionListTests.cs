// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.DevlinkService;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>A machine knows which PC is connected with it.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class SessionListTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Pc_IsThereOnce_UntilSomeTimeAfterItsLastConnection()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero));
        await using PairedMachine machine = await PairedMachine.StartAsync(time);
        await using IAsyncEnumerator<DevlinkSession[]> sessions = machine.Machine.Open<IDevlink>().WatchSessionsAsync().GetAsyncEnumerator();
        Assert.IsEmpty(await NextAsync(sessions));

        SslStream first = await ConnectAsync(machine);
        DevlinkSession session = (await NextAsync(sessions)).Single();
        Assert.AreEqual(new DevlinkSession(Environment.MachineName, "127.0.0.1", time.GetUtcNow()), session);

        // A second connection is the same PC, and nothing changes when only one of them ends.
        SslStream second = await ConnectAsync(machine);
        await first.DisposeAsync();
        await UntilAsync(() => machine.Server.Gate.Counts.Proven == 1);
        time.Advance(SessionList.Linger * 2);

        // The next command comes in time.
        await second.DisposeAsync();
        await UntilAsync(() => machine.Server.Gate.Counts.Proven == 0);
        time.Advance(SessionList.Linger / 2);
        SslStream third = await ConnectAsync(machine);
        time.Advance(SessionList.Linger * 2);
        ValueTask<bool> next = sessions.MoveNextAsync();
        Assert.IsFalse(next.IsCompleted);

        await third.DisposeAsync();
        await UntilAsync(() => machine.Server.Gate.Counts.Proven == 0);
        time.Advance(SessionList.Linger);
        Assert.IsTrue(await next.AsTask().WaitAsync(s_timeout));
        Assert.IsEmpty(sessions.Current);
    }

    [TestMethod]
    public async Task PcWithAnotherKey_IsNeverThere()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await using IAsyncEnumerator<DevlinkSession[]> sessions = machine.Machine.Open<IDevlink>().WatchSessionsAsync().GetAsyncEnumerator();
        Assert.IsEmpty(await NextAsync(sessions));
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using (X509Certificate2 stranger = PairingFile.CreateCertificate("STRANGER", key)) await MelodyDeviceTests.AssertClosedAsync(machine.ConnectAsync(stranger));

        await using SslStream paired = await ConnectAsync(machine);
        Assert.AreEqual(Environment.MachineName, (await NextAsync(sessions)).Single().Pc);
    }

    [TestMethod]
    public async Task APcThatIsAdded_GetsIn_UntilItIsRemoved()
    {
        PairedMachine.RequireTls13();
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        using PcKey laptop = PcKey.LoadOrCreate(Path.Combine(machine.Folder, "laptop"));
        await using var refused = new MelodyDevice(machine.Known, laptop);
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => refused.Open<IEcho>().EchoAsync("let me in"))).Code);

        await machine.Device.AddPcAsync("laptop", laptop.Hash);
        await using var device = new MelodyDevice(machine.Known, laptop);
        Assert.AreEqual("hello", await device.Open<IEcho>().EchoAsync("hello"));
        PairedPc[] pcs = [new(null, machine.Key.Hash), new("laptop", laptop.Hash)];
        Assert.AreSequenceEqual(pcs, await device.Open<IDevlink>().ListPcsAsync());

        // Its name is the one that it was given, and not the one in its certificate.
        await using IAsyncEnumerator<DevlinkSession[]> sessions = machine.Machine.Open<IDevlink>().WatchSessionsAsync().GetAsyncEnumerator();
        CollectionAssert.AreEquivalent((string[])[Environment.MachineName, "laptop"], (await NextAsync(sessions)).Select(static session => session.Pc).ToArray());

        // The next process of the service knows it too.
        await machine.RestartAsync();
        Assert.AreEqual("hello again", await device.Open<IEcho>().EchoAsync("hello again"));

        // It cannot lock itself out by mistake. Another PC can, and that ends its connections at once.
        Assert.Contains("is this PC", (await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.RemovePcAsync("laptop"))).Message);
        await using SslStream open = await ConnectAsync(machine, laptop);
        Assert.IsEmpty(machine.Machine.RemovedPcs);
        await machine.Device.RemovePcAsync("laptop");
        Assert.AreEqual(laptop.Hash, machine.Machine.RemovedPcs.Single(), "System ends its questions too.");
        await Assert.ThrowsAsync<IOException>(() => ReadToEndAsync(open).WaitAsync(s_timeout));
        Assert.AreEqual(JsonRpcErrorCodes.Denied, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.Open<IEcho>().EchoAsync("and now?"))).Code);
        Assert.AreSequenceEqual([pcs[0]], await machine.Device.Open<IDevlink>().ListPcsAsync());
        Assert.AreEqual("still here", await machine.Device.Open<IEcho>().EchoAsync("still here"));
    }

    [TestMethod]
    public async Task EachPc_OpensContractsInItsOwnName()
    {
        var echo = new Echo();
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: echo);
        await machine.Device.Open<IEcho>().EchoAsync("one");
        Assert.AreEqual(new RelayedPc(machine.Key.Hash, Environment.MachineName), echo.Pc);

        using PcKey laptop = PcKey.LoadOrCreate(Path.Combine(machine.Folder, "laptop"));
        await machine.Device.AddPcAsync("laptop", laptop.Hash);
        await using var device = new MelodyDevice(machine.Known, laptop);
        await device.Open<IEcho>().EchoAsync("two");
        Assert.AreEqual(new RelayedPc(laptop.Hash, "laptop"), echo.Pc);
        await machine.Device.Open<IEcho>().EchoAsync("three");
        Assert.AreEqual(machine.Key.Hash, echo.Pc!.Key);
    }

    private static async Task ReadToEndAsync(SslStream stream)
    {
        var buffer = new byte[1024];
        while (await stream.ReadAsync(buffer) > 0)
        {
        }
        throw new IOException("The machine has closed the connection.");
    }

    /// <summary>Connects as a paired PC, by default as the first one. The answer proves that the machine has counted the connection.</summary>
    private static async Task<SslStream> ConnectAsync(PairedMachine machine, PcKey? key = null)
    {
        SslStream stream = await machine.ConnectAsync((key ?? machine.Key).Certificate);
        await stream.WriteAsync("GET /nothing HTTP/1.1\r\nHost: machine\r\n\r\n"u8.ToArray());
        await stream.ReadExactlyAsync(new byte[1]).AsTask().WaitAsync(s_timeout);
        return stream;
    }

    private static async Task<DevlinkSession[]> NextAsync(IAsyncEnumerator<DevlinkSession[]> sessions)
    {
        Assert.IsTrue(await sessions.MoveNextAsync().AsTask().WaitAsync(s_timeout));
        return sessions.Current;
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (long end = Environment.TickCount64 + (long)s_timeout.TotalMilliseconds; !condition(); await Task.Delay(1)) Assert.IsLessThan(end, Environment.TickCount64);
    }
}
