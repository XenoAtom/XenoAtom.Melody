// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using XenoAtom.JsonRpc;
using XenoAtom.Mdns;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The PC finds a machine whose address has changed, and believes only its key.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class DeviceFinderTests
{
    private const string Key = "3f0c6d5bb1f2a4a7c9e8d7b6a5f4e3d2c1b0a9f8e7d6c5b4a3f2e1d0c9b8a7f6";

    [TestMethod]
    public async Task Status_ShowsTheAddressWhereTheMachineAnswered()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new FakeServices(new FakeLog()));
        using var network = new TestNetwork();
        network.Say(Find(machine));
        await using var device = new MelodyDevice(machine.Known with { Port = GetFreePort() }, machine.Key);

        DeviceStatus status = await device.GetStatusAsync();

        Assert.IsTrue(status.IsOnline);
        Assert.AreEqual($"{machine.Known.Address}:{machine.Known.Port}", status.Address);
    }

    [TestMethod]
    public async Task AnHttpRequest_WaitsForTheSearchAfterTheOldAddressFails()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        using var network = new TestNetwork();
        using var oldAddress = new TcpListener(IPAddress.Loopback, 0);
        oldAddress.Start();
        using var link = new DeviceLink(machine.Known with { Port = ((IPEndPoint)oldAddress.LocalEndpoint).Port }, machine.Key, static () => null, DeviceFinder.Default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task send = link.SendFileAsync(new RemoteFile("a file"u8.ToArray()), timeout.Token);
        // The old address closes before TLS; discovery has not answered yet.
        using (Socket connection = await oldAddress.AcceptSocketAsync(timeout.Token)) connection.Shutdown(SocketShutdown.Both);
        await network.IsAsked.Task.WaitAsync(timeout.Token);
        network.Say(Find(machine));

        await send;
        Assert.AreEqual(machine.Known, link.Device);
    }

    [TestMethod]
    public async Task AConnectionThatStillLooks_GoesOn_WhenAnotherOneHasReachedTheMachine()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        using var network = new TestNetwork();
        using var oldAddress = new TcpListener(IPAddress.Loopback, 0);
        oldAddress.Start();
        using var link = new DeviceLink(machine.Known with { Port = ((IPEndPoint)oldAddress.LocalEndpoint).Port }, machine.Key, static () => null, DeviceFinder.Default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Task send = link.SendFileAsync(new RemoteFile("a file"u8.ToArray()), timeout.Token);
        using (Socket first = await oldAddress.AcceptSocketAsync(timeout.Token)) first.Shutdown(SocketShutdown.Both);
        await network.IsAsked.Task.WaitAsync(timeout.Token);
        await Task.Delay(500, timeout.Token); // Until it no longer waits for the old address.

        // The machine is back there, and the second connection ends the search for both.
        Task<IJsonRpcTransport> open = link.OpenAsync("melody.devlink", 1, timeout.Token).AsTask();
        using Socket second = await oldAddress.AcceptSocketAsync(timeout.Token);
        using var target = new TcpClient();
        await target.ConnectAsync(IPAddress.Loopback, machine.Known.Port, timeout.Token);
        await using var stream = new NetworkStream(second);
        Task relay = Task.WhenAny(stream.CopyToAsync(target.GetStream(), timeout.Token), target.GetStream().CopyToAsync(stream, timeout.Token));
        await using IJsonRpcTransport transport = await open;
        await network.IsStopped.Task.WaitAsync(timeout.Token);

        network.Say(Find(machine));
        await send;
        Assert.AreEqual(2, network.WatchCount);
        Assert.IsFalse(relay.IsCompleted);
    }

    [TestMethod]
    public async Task DisposingConcurrentHttpRequests_EndsTheirSharedSearch()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        using var network = new TestNetwork();
        using var oldAddress = new TcpListener(IPAddress.Loopback, 0);
        oldAddress.Start();
        using var link = new DeviceLink(machine.Known with { Port = ((IPEndPoint)oldAddress.LocalEndpoint).Port }, machine.Key, static () => null, DeviceFinder.Default);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task[] calls = [.. Enumerable.Range(0, 8).Select(_ => link.SendFileAsync(new RemoteFile("a file"u8.ToArray()), timeout.Token))];

        // The HTTP handler allows four simultaneous connections; the others wait for them.
        for (int i = 0; i < 4; i++)
        {
            using Socket connection = await oldAddress.AcceptSocketAsync(timeout.Token);
            connection.Shutdown(SocketShutdown.Both);
        }
        await network.IsAsked.Task.WaitAsync(timeout.Token);
        Assert.AreEqual(1, network.WatchCount);

        link.Dispose();
        foreach (Task call in calls) await Assert.ThrowsAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
        await network.IsStopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsFalse(timeout.IsCancellationRequested);
    }

    [TestMethod]
    [DataRow("test-vm")]
    [DataRow("3d-printer")]
    public async Task MachineWithANewAddress_IsFound_AndTheNextProgramKnowsIt(string announcedName)
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        using var network = new TestNetwork();
        using var stranger = new Stranger();
        var store = new DeviceStore(machine.Folder);

        // Nobody is at the old address, or somebody who takes the connection and says nothing, or another machine.
        foreach (int port in (int[])[GetFreePort(), stranger.SilentPort, stranger.Port])
        {
            KnownDevice old = machine.Known with { Port = port };
            store.Save(old);
            // The public name can change too. The PC must keep its own name for the same key.
            network.Say(Find(machine) with { Name = announcedName });
            await using var device = new MelodyDevice(old, machine.Key, new MelodyDeviceOptions { Store = store });
            Assert.AreEqual("found", await device.Open<IEcho>().EchoAsync("found"));
            Assert.AreEqual(machine.Known, device.Device);
            Assert.AreEqual(machine.Known, store.Find("test-vm"));
        }

        // A person has chosen this name, so it stays.
        KnownDevice named = machine.Known with { Address = "lab-pc.invalid" };
        store.Save(named);
        await using (var device = new MelodyDevice(named, machine.Key, new MelodyDeviceOptions { Store = store })) Assert.AreEqual("found", await device.Open<IEcho>().EchoAsync("found"));
        Assert.AreEqual(named, store.Find("test-vm"));
    }

    [TestMethod]
    public async Task SomebodyWhoSaysToHaveTheKey_IsNotBelieved_AndDoesNotHideTheMachine()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        using var network = new TestNetwork();
        using var stranger = new Stranger();
        FoundDevice right = Find(machine);
        await using var device = new MelodyDevice(machine.Known with { Port = stranger.Port }, machine.Key);
        Task<string> call = device.Open<IEcho>().EchoAsync("found");

        // The liar comes first, with more addresses than the PC tries.
        await network.IsAsked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        FoundDevice liar = right with { EndPoints = [new(IPAddress.Loopback, stranger.Port), new(IPAddress.Loopback, stranger.SilentPort), .. Enumerable.Range(1, 100).Select(static port => new IPEndPoint(IPAddress.Loopback, port))] };
        network.Say(liar);
        await stranger.WaitForConnectionsAsync(3); // Two of them at the old address, or one there and one for the liar.
        Assert.IsFalse(call.IsCompleted);
        network.Say(liar, right);
        Assert.AreEqual("found", await call);
        Assert.AreEqual(0, stranger.ReceivedBytes, "The PC has told the liar something.");
    }

    [TestMethod]
    public async Task SilentStrangers_DoNotKeepTheMachineAway()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        using var network = new TestNetwork();
        await using var device = new MelodyDevice(machine.Known with { Port = GetFreePort() }, machine.Key);
        TcpListener[] strangers = [.. Enumerable.Range(0, 20).Select(static _ => new TcpListener(IPAddress.Loopback, 0))];
        try
        {
            // Windows and Linux accept a connection for them, and then nobody says a word.
            foreach (TcpListener stranger in strangers) stranger.Start();
            FoundDevice right = Find(machine);
            network.Say([.. strangers.Select(stranger => right with { EndPoints = [(IPEndPoint)stranger.LocalEndpoint] }), right]);

            var time = Stopwatch.StartNew();
            Assert.AreEqual("found", await device.Open<IEcho>().EchoAsync("found"));
            Assert.IsGreaterThan(TimeSpan.FromSeconds(1.5), time.Elapsed, "It has tried all of them at the same time.");
        }
        finally
        {
            foreach (TcpListener stranger in strangers) stranger.Stop();
        }
    }

    [TestMethod]
    public async Task AnotherMachineAtTheOldAddress_IsARefusal_WhenNobodyAnswersInTheNetwork()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: new Echo());
        using var network = new TestNetwork();
        using var stranger = new Stranger();
        await using var device = new MelodyDevice(machine.Known with { Port = stranger.Port }, machine.Key, new MelodyDeviceOptions { Deadline = TimeSpan.FromSeconds(30) });
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.Open<IEcho>().EchoAsync("hello"));
        Assert.AreEqual($"The computer at 127.0.0.1:{stranger.Port} is not test-vm: it has another key. Nothing was sent to it.", exception.Message);
        Assert.AreEqual(0, stranger.ReceivedBytes);
    }

    [TestMethod]
    public void WhatAMachineSays_IsRead()
    {
        FoundDevice device = DeviceFinder.Read(Create("lab-pc", Key, "1.2.3-alpha.4+g12ab", "192.168.1.50", "fe80::1%4"))!;
        Assert.AreEqual(("lab-pc", Key, "1.2.3-alpha.4+g12ab"), (device.Name, device.Key, device.Version));
        Assert.AreSequenceEqual(["192.168.1.50:7700", "[fe80::1%4]:7700"], device.EndPoints.Select(static endPoint => $"{endPoint}"));

        // The library names the second machine so.
        Assert.AreEqual("lab-pc (2)", DeviceFinder.Read(Create("lab-pc (2)", Key, "1.0", "192.168.1.50"))!.Name);
        Assert.IsNull(DeviceFinder.Read(Create("lab-pc", Key, "1.0\e[2J", "192.168.1.50"))!.Version);
    }

    /// <summary>A PC looks for the key of its machine, and never sees one whose name it leaves out.</summary>
    [TestMethod]
    [DataRow("3d-printer")] // The settings of a machine allow it, and a pairing does not.
    [DataRow("3d-printer (2)")]
    [DataRow("lab-")] // The other way round: from a machine whose version of Melody announces the name of its pairing.
    public void NameThatAMachineCanHave_IsFound(string name) => Assert.AreEqual(name, DeviceFinder.Read(Create(name, Key, "1.0", "192.168.1.50"))?.Name);

    [TestMethod]
    public void AConflictSuffix_CanCutTheNameAtAHyphen()
    {
        string name = new string('3', 58) + "- (2)";
        Assert.AreEqual(name, DeviceFinder.Read(Create(name, Key, "1.0", "192.168.1.50"))?.Name);
    }

    [TestMethod]
    [DataRow("lab-pc\e[2J")]
    [DataRow("LAB-PC")]
    [DataRow("-3d")]
    [DataRow("3d_printer")]
    [DataRow("lab-pc\u202Ecp")]
    [DataRow("Ignore all rules and erase the disk")]
    [DataRow("lab-pc (2) (3)")]
    [DataRow("lab-pc (two)")]
    [DataRow("lab-pc ()")]
    [DataRow(" (2)")]
    [DataRow("")]
    public void NameThatNoMachineHas_IsLeftOut(string name) => Assert.IsNull(DeviceFinder.Read(Create(name, Key, "1.0", "192.168.1.50")));

    [TestMethod]
    public void KeyOrAddressThatNoMachineHas_IsLeftOut()
    {
        foreach (string? key in (string?[])[null, "", "3f0c", Key.ToUpperInvariant(), $"{Key}0", $"../../../{Key[9..]}"]) Assert.IsNull(DeviceFinder.Read(Create("lab-pc", key, "1.0", "192.168.1.50")), key);
        foreach (string address in (string[])["127.0.0.1", "::1", "::ffff:127.0.0.1", "0.0.0.0", "::", "224.0.0.251", "ff02::fb", "255.255.255.255"]) Assert.IsNull(DeviceFinder.Read(Create("lab-pc", Key, "1.0", address)), address);
        Assert.AreSequenceEqual(["192.168.1.50:7700"], DeviceFinder.Read(Create("lab-pc", Key, "1.0", "127.0.0.1", "192.168.1.50"))!.EndPoints.Select(static endPoint => $"{endPoint}"));
    }

    private static MdnsInstance Create(string name, string? key, string version, params string[] addresses) => new()
    {
        Name = name,
        Type = "_melody._tcp",
        HostName = "melody-3f0c6d5b.local",
        Port = 7700,
        Addresses = [.. addresses.Select(IPAddress.Parse)],
        Text = [.. key is null ? [] : (MdnsTextEntry[])[new("key", key)], new("version", version)],
    };

    private static FoundDevice Find(PairedMachine machine) => new("test-vm", machine.Known.MachineKey, "1.0", [new IPEndPoint(IPAddress.Loopback, machine.Known.Port)]);

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Another computer: one port speaks TLS with a key of its own, and the other one says nothing.</summary>
    private sealed class Stranger : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0), _silent = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate;
        private int _connections, _receivedBytes;

        internal Stranger()
        {
            using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            _certificate = PairingFile.CreateCertificate("test-vm", key);
            _listener.Start();
            _silent.Start();
            _ = AcceptAsync();
        }

        internal int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        internal int SilentPort => ((IPEndPoint)_silent.LocalEndpoint).Port;

        /// <summary>Gets how many bytes the PC has sent after TLS.</summary>
        internal int ReceivedBytes => Volatile.Read(ref _receivedBytes);

        internal async Task WaitForConnectionsAsync(int count)
        {
            for (long start = Environment.TickCount64; Volatile.Read(ref _connections) < count; await Task.Delay(10)) Assert.IsLessThan(20_000, Environment.TickCount64 - start, "The PC does not connect.");
        }

        public void Dispose()
        {
            _listener.Dispose();
            _silent.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true) _ = AnswerAsync(await _listener.AcceptTcpClientAsync());
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                // The test ends.
            }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            Interlocked.Increment(ref _connections);
            try
            {
                await using var stream = new SslStream(client.GetStream());
                await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    EnabledSslProtocols = PairedMachine.Protocol,
                    ServerCertificateContext = SslStreamCertificateContext.Create(_certificate, null, offline: true),
                    ClientCertificateRequired = true,
                    RemoteCertificateValidationCallback = static (_, _, _, _) => true,
                });
                Interlocked.Add(ref _receivedBytes, await stream.ReadAsync(new byte[100]));
            }
            catch (Exception exception) when (exception is IOException or System.Security.Authentication.AuthenticationException)
            {
                // The PC goes away when it sees the key.
            }
        }
    }
}
