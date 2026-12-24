// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The address and the clock of a machine, as a program in it and the PC see them.
/// </summary>
[TestClass]
public sealed class NetworkTests : VmTest
{
    private const string Address = "10.0.2.15/24", Router = "10.0.2.2";

    // What QEMU gives to the first card.
    private const string HardwareAddress = "52:54:00:12:34:56";
    private const int EchoPort = 8080;

    [TestMethod]
    public async Task The_VM_gets_an_address()
    {
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, ForwardedPorts = [EchoPort] });
        INetwork network = vm.Open<INetwork>();
        NetworkState state = await WaitForNetworkAsync(network, "both addresses", static state => state.IsOnline && state.Cards.Single().Addresses is var addresses && addresses.Contains(Address) && addresses.Any(static address => address.Contains(':')));
        NetworkCard card = state.Cards.Single();
        TestContext.WriteLine($"{card.Name}: {string.Join(", ", card.Addresses)}");
        // QEMU names no router and no name server to a machine that reaches nothing outside. Its IPv6 router makes the machine online.
        Assert.AreEqual((true, null, "dhcp", null), (card.HasCable, card.Gateway, card.Source, card.Problem));
        Assert.IsEmpty(state.DnsServers);

        // The PC reaches a service.
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        Assert.AreEqual("allowed", await granted.TryAsync("echo", $"{EchoPort}"));
        using (TcpClient client = await ConnectAsync(vm)) await AssertEchoAsync(client, "hello");

        // The figures of the plan. The kernel counts from its start, and the last message comes with the condition network.address.
        ServiceTrace trace = (await vm.Open<IServices>().GetBootTraceAsync()).Services.Single(static service => service.Service == "melody.network");
        List<LogEntry> messages = await ReadAsync(vm.Open<ILog>(), new LogQuery(Component: "melody.network"));
        int answer = messages.FindIndex(static entry => entry.Text.Contains(Address, StringComparison.Ordinal));
        int question = messages.FindLastIndex(answer, static entry => entry.Text.Contains("no address", StringComparison.Ordinal));
        TimeSpan started = TimeSpan.FromMicroseconds(trace.Started!.Value), ready = TimeSpan.FromMicroseconds(trace.Ready!.Value), asked = messages[question].Uptime, answered = messages[answer].Uptime;
        TestContext.WriteLine($"The process of melody.network started {started.TotalMilliseconds:0} ms after the kernel, was ready {(ready - started).TotalMilliseconds:0} ms later, asked for an address {(asked - ready).TotalMilliseconds:0} ms after that, and got it in {(answered - asked).TotalMilliseconds:0} ms.");
        // A lost question is asked again after a second. The time before the question is the start of .NET, and that of melody.devices, which loads the driver of the card.
        Assert.IsLessThan(TimeSpan.FromSeconds(1) * VmRun.Current.TimeoutFactor, answered - asked);
        Assert.IsLessThan(TimeSpan.FromSeconds(5) * VmRun.Current.TimeoutFactor, answered - started);

        // A service with the network reads who answers names. It cannot change that, or an address.
        Assert.AreEqual("allowed", await granted.TryAsync("read", "/run/melody/network/resolv.conf"));
        Assert.AreEqual("allowed", await granted.TryAsync("read", "/etc/resolv.conf"));
        foreach ((string action, string argument) in ((string, string)[])[("create", "/run/melody/network/new"), ("write", "/run/melody/network/resolv.conf"), ("add-address", "10.0.2.99"), ("bind-tcp", "8081")])
            Assert.StartsWith("refused: ", await granted.TryAsync(action, argument), $"{action} {argument}");
        IProbe probe = vm.Open<IProbe>();
        foreach ((string action, string argument) in ((string, string)[])[("read", "/run/melody/network/resolv.conf"), ("connect", $"{Router}:53"), ("listen", ""), ("add-address", "10.0.2.99")])
            Assert.StartsWith("refused: ", await probe.TryAsync(action, argument), $"{action} {argument}");

        // Without its cable. The address stays for 10 seconds, because most cables are back earlier. Nobody reaches the machine meanwhile, so the log tells afterwards what has happened.
        ILog log = vm.Open<ILog>();
        await probe.LogAsync("The cable is pulled", 1, 1);
        var clock = Stopwatch.StartNew();
        await vm.SetCableAsync(false);
        await Task.Delay(TimeSpan.FromSeconds(13) * VmRun.Current.TimeoutFactor, TestContext.CancellationToken);
        TimeSpan withoutCable = clock.Elapsed;
        await vm.SetCableAsync(true);
        (TimeSpan pulled, LogEntry gone, LogEntry back) = await RetryAsync("the address again", async cancellationToken =>
        {
            List<LogEntry> entries = [];
            await foreach (LogEntry entry in log.QueryAsync(new LogQuery(Count: 1000), cancellationToken)) entries.Add(entry);
            LogEntry pulled = entries.Single(static entry => entry.Text == "The cable is pulled 1");
            LogEntry[] messages = [.. entries.Where(entry => entry.Component == "melody.network" && entry.Uptime > pulled.Uptime)];
            return (messages is [_, _, ..], (pulled.Uptime, messages.FirstOrDefault()!, messages.ElementAtOrDefault(1)!));
        });
        Assert.Contains("no cable", gone.Text);
        Assert.Contains(Address, back.Text);
        TimeSpan offline = gone.Uptime - pulled, online = back.Uptime - pulled - withoutCable;
        TestContext.WriteLine($"The network was gone {offline.TotalSeconds:0.0} s after the cable, and back {online.TotalMilliseconds:0} ms after it.");
        Assert.IsGreaterThan(9, offline.TotalSeconds);
        Assert.IsLessThan(TimeSpan.FromSeconds(2) * VmRun.Current.TimeoutFactor, online);
        state = await WaitForNetworkAsync(network, "the network", static state => state.IsOnline);
        Assert.IsTrue(state.Cards.Single().HasCable);
        using (TcpClient client = await ConnectAsync(vm)) await AssertEchoAsync(client, "again");

        // Nobody answers the question for the time here, and that is worth one message for each time server, not one for each attempt. With the cable, it is another network, and each server is asked and reported again.
        foreach (string service in (string[])["melody.network", "melody.time"])
        {
            string[] warnings = [.. (await ReadAsync(log, new LogQuery(Level: LogLevel.Warn, Component: service))).Where(entry => entry.Uptime < back.Uptime).Select(static entry => entry.Text)];
            foreach (string warning in warnings) TestContext.WriteLine($"{service}: {warning}");
            CollectionAssert.AllItemsAreUnique(warnings);
        }
    }

    [TestMethod]
    public async Task The_network_service_dies_and_hangs_without_cutting_a_connection()
    {
        await using var vm = await MelodyVm.StartAsync(new()
        {
            Image = await VmImage.WithTestServices, ForwardedPorts = [EchoPort], IsLongTest = true, KernelArguments = ["melody.test_crash=service-signals"],
        });
        INetwork network = vm.Open<INetwork>();
        IServices services = vm.Open<IServices>();
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        await WaitForNetworkAsync(network, "the address", static state => state.IsOnline && state.Cards.Single().Addresses.Contains(Address));
        Assert.AreEqual("allowed", await granted.TryAsync("echo", $"{EchoPort}"));
        using TcpClient client = await ConnectAsync(vm);

        foreach ((string signal, string reason) in ((string, string)[])[("kill", "SIGKILL"), ("stop", "It has not answered for 15 seconds.")])
        {
            int processId = (await GetStatusAsync(services, "melody.network")).ProcessId!.Value;
            var clock = Stopwatch.StartNew();
            await SendSignalAsync(vm, "melody.network", signal);

            // The connection carries data all the time.
            int count = 0;
            await RetryAsync("another process of melody.network", async cancellationToken =>
            {
                await AssertEchoAsync(client, $"{signal} {++count}");
                ServiceStatus status = await GetStatusAsync(services, "melody.network", cancellationToken);
                return (status.State == ServiceState.Ready && status.ProcessId != processId, status);
            });
            NetworkState state = await WaitForNetworkAsync(network, "the address", static state => state.IsOnline);
            TestContext.WriteLine($"{signal}: another process after {clock.Elapsed.TotalSeconds:0.0} s, and {count} messages meanwhile.");
            CollectionAssert.Contains(state.Cards.Single().Addresses, Address);
            Assert.Contains(reason, (await services.ExplainAsync("melody.network")).LastFailure!);
            await AssertEchoAsync(client, "afterwards");
        }
    }

    [TestMethod]
    public async Task A_fixed_address_and_a_name_server_are_used()
    {
        const string Group = "melody.network", Card = $"cards/{HardwareAddress}";
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new()
        {
            Image = await VmImage.WithTestServices, Disk = disk, Address = "10.0.2.50",
            KernelArguments = [$"melody.set=melody.network:{Card}/address=10.0.2.50/24", $"melody.set=melody.network:{Card}/gateway={Router}"],
        });
        INetwork network = vm.Open<INetwork>();
        NetworkState state = await WaitForNetworkAsync(network, "the fixed address", static state => state.Cards.Single().Addresses.Contains("10.0.2.50/24"));
        Assert.AreEqual((HardwareAddress, "setting"), (state.Cards.Single().HardwareAddress, state.Cards.Single().Source));
        CollectionAssert.DoesNotContain(state.Cards.Single().Addresses, Address);

        // A value of this machine counts at once. The probe is the name server, and asks it with the C library.
        SettingsState before = await vm.Device.GetSettingsAsync(Group);
        SettingsOutcome outcome = await vm.Device.ChangeSettingsAsync(Group, before.View, [new("nameServers", SettingEditKind.Set, """["127.0.0.1"]""")]);
        Assert.AreEqual(SettingsResult.Saved, outcome.Change?.Result, outcome.Change?.Error);
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        Assert.AreEqual("allowed", await granted.TryAsync("answer-names", "melody.test 10.9.8.7"));
        Assert.AreEqual("allowed: 10.9.8.7", await granted.TryAsync("resolve", "melody.test"));
        Assert.StartsWith("refused: ", await granted.TryAsync("resolve", "other.test"));
        Assert.Contains("127.0.0.1", await granted.TryAsync("resolve", "localhost"));

        // The command line is stronger, and pins the whole entry of the card. Nobody could try another address now, so it is refused. The other value of this machine counts also after the next start.
        await AssertSettingsAsync();
        JsonRpcException hidden = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Device.ChangeSettingsAsync(Group, outcome.State!.View, [new($"{Card}/address", SettingEditKind.Set, "\"10.0.2.51/24\"")]));
        Assert.AreEqual(SettingsErrorCodes.Hidden, hidden.Code, hidden.Message);
        await vm.ResetAsync();
        await vm.Console.WaitForAsync("The data of Melody is on ");
        await vm.Console.WaitForAsync("Confirmed active generation");
        await AssertSettingsAsync();

        async Task AssertSettingsAsync()
        {
            NetworkState state = await WaitForNetworkAsync(network, "the router", static state => state.IsOnline);
            Assert.AreEqual(Router, state.Cards.Single().Gateway);
            CollectionAssert.Contains(state.Cards.Single().Addresses, "10.0.2.50/24");
            CollectionAssert.AreEqual(new[] { "127.0.0.1" }, state.DnsServers);
            SettingsState settings = await RetryAsync("the settings", async cancellationToken => (true, await vm.Device.GetSettingsAsync(Group, cancellationToken)));
            CollectionAssert.AreEquivalent(new[] { """nameServers=["127.0.0.1"] machine""", $"{Card}/address=\"10.0.2.50/24\" command-line", $"{Card}/gateway=\"{Router}\" command-line" }, settings.Values.Select(static setting => $"{setting.Path}={setting.Value} {setting.Source}").ToArray());
        }
    }

    [TestMethod]
    public async Task The_clock_comes_from_the_network()
    {
        await using var server = new TimeServer();
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new()
        {
            Image = await VmImage.WithTestServices, Disk = disk, Network = VmNetwork.Full, StartTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
            KernelArguments = [$"melody.set=melody.time:servers={Router}:{server.Port}", "melody.test_crash=service-signals"],
        });
        NetworkState network = await WaitForNetworkAsync(vm.Open<INetwork>(), "the router", static state => state.Cards.Single().Gateway is not null);
        Assert.AreEqual(Router, network.Cards.Single().Gateway);
        CollectionAssert.AreEqual(new[] { "10.0.2.3" }, network.DnsServers);

        ITime time = vm.Open<ITime>();
        ClockState state = await WaitForClockAsync("the time of the server", static state => state.IsSynchronized);
        AssertIsNow(state);
        ServiceTrace trace = (await vm.Open<IServices>().GetBootTraceAsync()).Services.Single(static service => service.Service == "melody.time");
        LogEntry message = (await ReadAsync(vm.Open<ILog>(), new LogQuery(Component: "melody.time"))).First(static entry => entry.Text.Contains("the time of 10.0.2.2:", StringComparison.Ordinal));
        LogEntry addressMessage = (await ReadAsync(vm.Open<ILog>(), new LogQuery(Component: "melody.network"))).First(static entry => entry.Text.Contains(Address, StringComparison.Ordinal));
        TimeSpan started = TimeSpan.FromMicroseconds(trace.Started!.Value), ready = TimeSpan.FromMicroseconds(trace.Ready!.Value);
        // The service can ask when it is ready and the machine has an address. As above, the start of .NET has a limit of its own.
        TimeSpan canAsk = ready > addressMessage.Uptime ? ready : addressMessage.Uptime;
        TestContext.WriteLine($"{message.Text} It was {(message.Uptime - canAsk).TotalMilliseconds:0} ms after the service could ask, and {(message.Uptime - started).TotalMilliseconds:0} ms after the start of its process.");
        Assert.IsLessThan(TimeSpan.FromSeconds(2) * VmRun.Current.TimeoutFactor, message.Uptime - canAsk);
        Assert.IsLessThan(TimeSpan.FromSeconds(5) * VmRun.Current.TimeoutFactor, message.Uptime - started);

        var clock = Stopwatch.StartNew();
        await RetryAsync("the hardware clock", async _ =>
        {
            DateTimeOffset hardware = await vm.GetHardwareClockAsync();
            return ((DateTimeOffset.UtcNow - hardware).Duration() < TimeSpan.FromSeconds(3), hardware);
        });
        TestContext.WriteLine($"The hardware clock was right {clock.Elapsed.TotalSeconds:0.0} s later.");

        // Without an answer, the next process of the service still knows that the clock is right.
        server.IsSilent = true;
        state = await time.GetStateAsync();
        IServices services = vm.Open<IServices>();
        int processId = (await GetStatusAsync(services, "melody.time")).ProcessId!.Value;
        await SendSignalAsync(vm, "melody.time", "kill");
        await RetryAsync("another process of melody.time", async cancellationToken =>
        {
            ServiceStatus status = await GetStatusAsync(services, "melody.time", cancellationToken);
            return (status.State == ServiceState.Ready && status.ProcessId != processId, status);
        });
        ClockState next = await WaitForClockAsync("the state of the clock", static _ => true);
        Assert.AreEqual((true, state.Server, state.LastAnswer), (next.IsSynchronized, next.Server, next.LastAnswer));
        AssertIsNow(next);

        // The machine starts again, still without an answer.
        await vm.ResetAsync();
        await vm.Console.WaitForAsync("The data of Melody is on ");
        await vm.Console.WaitForAsync("Confirmed active generation");
        state = await WaitForClockAsync("the state of the clock", static _ => true);
        Assert.IsFalse(state.IsSynchronized);
        AssertIsNow(state);

        Task<ClockState> WaitForClockAsync(string what, Func<ClockState, bool> isRight) => RetryAsync(what, async cancellationToken =>
        {
            ClockState state = await time.GetStateAsync(cancellationToken);
            return (isRight(state), state);
        });

        // The answer needs a moment, and the hardware clock has only full seconds.
        void AssertIsNow(ClockState state)
        {
            TimeSpan difference = DateTimeOffset.UtcNow - state.Now;
            TestContext.WriteLine($"The clock is {difference.TotalMilliseconds:0} ms behind this PC, with the way of the answer.");
            Assert.IsLessThan(TimeSpan.FromSeconds(3), difference.Duration());
        }
    }

    private Task<NetworkState> WaitForNetworkAsync(INetwork network, string what, Func<NetworkState, bool> isRight) => RetryAsync(what, async cancellationToken =>
    {
        NetworkState state = await network.GetStateAsync(cancellationToken);
        return (state.Cards.Length > 0 && isRight(state), state);
    });

    private async Task<TcpClient> ConnectAsync(MelodyVm vm)
    {
        var client = new TcpClient { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, vm.GetPort(EchoPort), TestContext.CancellationToken);
        return client;
    }

    private async Task AssertEchoAsync(TcpClient client, string text)
    {
        byte[] sent = Encoding.UTF8.GetBytes(text), received = new byte[sent.Length];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10) * VmRun.Current.TimeoutFactor);
        await client.GetStream().WriteAsync(sent, timeout.Token);
        await client.GetStream().ReadExactlyAsync(received, timeout.Token);
        Assert.AreEqual(text, Encoding.UTF8.GetString(received));
    }

    /// <summary>A time server on this PC (RFC 4330) with the time of the PC. A machine with <see cref="VmNetwork.Full"/> reaches it as <c>10.0.2.2</c>.</summary>
    private sealed class TimeServer : IAsyncDisposable
    {
        private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stopping = new();
        private readonly Task _answering;

        internal TimeServer() => _answering = Task.Run(AnswerAsync);

        internal int Port => ((IPEndPoint)_socket.Client.LocalEndPoint!).Port;

        /// <summary>Gets or sets whether it hears the questions and answers none.</summary>
        internal bool IsSilent { get => Volatile.Read(ref field); set => Volatile.Write(ref field, value); }

        public async ValueTask DisposeAsync()
        {
            await _stopping.CancelAsync();
            await _answering;
            _socket.Dispose();
            _stopping.Dispose();
        }

        private async Task AnswerAsync()
        {
            while (true)
            {
                try
                {
                    UdpReceiveResult question = await _socket.ReceiveAsync(_stopping.Token);
                    if (question.Buffer.Length < 48 || IsSilent) continue;
                    var answer = new byte[48];
                    (answer[0], answer[1]) = ((4 << 3) | 4, 2); // Version 4, a server that asks a server with a real clock
                    question.Buffer.AsSpan(40, 8).CopyTo(answer.AsSpan(24));
                    foreach (int position in (ReadOnlySpan<int>)[32, 40]) BinaryPrimitives.WriteUInt64BigEndian(answer.AsSpan(position), GetTime());
                    await _socket.SendAsync(answer, question.RemoteEndPoint, _stopping.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (SocketException)
                {
                    // On Windows, the socket hears here that an earlier answer did not arrive.
                }
            }
        }

        private static ulong GetTime()
        {
            long ticks = DateTime.UtcNow.Ticks - new DateTime(1900, 1, 1).Ticks;
            return ((ulong)(uint)(ticks / TimeSpan.TicksPerSecond) << 32) | (((ulong)(ticks % TimeSpan.TicksPerSecond) << 32) / TimeSpan.TicksPerSecond);
        }
    }
}
