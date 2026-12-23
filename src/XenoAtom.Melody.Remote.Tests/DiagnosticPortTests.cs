// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>A tool of .NET connects with a service through a port of this PC. A socket of this computer is in the place of the service.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class DiagnosticPortTests
{
    private const string Service = "test.good";

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task TwoTools_HaveAConnectionEach()
    {
        await using Home home = await Home.StartAsync();
        await using DiagnosticPort port = home.Device.OpenDiagnosticPort(Service);
        await using Stream one = await ConnectAsync(port);
        using Socket serviceOfOne = await home.AcceptAsync();
        await using Stream two = await ConnectAsync(port);
        using Socket serviceOfTwo = await home.AcceptAsync();
        Assert.AreSequenceEqual([new(TunnelKind.Diagnostics, Service), new(TunnelKind.Diagnostics, Service)], home.Deploy.Tunnels);

        await Task.WhenAll(EchoAsync(one, serviceOfOne, 1), EchoAsync(two, serviceOfTwo, 2)).WaitAsync(s_timeout);

        // The end of one is not the end of the other.
        await one.DisposeAsync();
        Assert.AreEqual(0, await serviceOfOne.ReceiveAsync(new byte[1].AsMemory()).AsTask().WaitAsync(s_timeout));
        await EchoAsync(two, serviceOfTwo, 3).WaitAsync(s_timeout);

        static async Task EchoAsync(Stream tool, Socket service, byte value)
        {
            byte[] sent = new byte[1_000_000], received = new byte[sent.Length], answer = new byte[sent.Length];
            sent.AsSpan().Fill(value);
            await using var stream = new NetworkStream(service);
            await Task.WhenAll(tool.WriteAsync(sent).AsTask(), stream.ReadExactlyAsync(received).AsTask());
            await Task.WhenAll(stream.WriteAsync(received).AsTask(), tool.ReadExactlyAsync(answer).AsTask());
            Assert.IsFalse(answer.AsSpan().ContainsAnyExcept(value));
        }
    }

    [TestMethod]
    public async Task TheEndOfTheService_ComesAfterItsLastBytes()
    {
        await using Home home = await Home.StartAsync();
        await using DiagnosticPort port = home.Device.OpenDiagnosticPort(Service);
        await using Stream tool = await ConnectAsync(port);
        byte[] last = new byte[3_000_000];
        Random.Shared.NextBytes(last);
        Task sending = SendAsync(await home.AcceptAsync());
        var received = new MemoryStream();
        await tool.CopyToAsync(received).WaitAsync(s_timeout);
        CollectionAssert.AreEqual(last, received.ToArray());
        await sending;
        await UntilAsync(() => home.Machine.Server.Tunnels.OpenCount == 0);

        async Task SendAsync(Socket service)
        {
            using (service) await service.SendAsync(last);
        }
    }

    [TestMethod]
    public async Task TheEndOfATool_ComesAfterItsLastBytes()
    {
        await using Home home = await Home.StartAsync();
        await using DiagnosticPort port = home.Device.OpenDiagnosticPort(Service);
        await using (Stream tool = await ConnectAsync(port)) await tool.WriteAsync("the last words"u8.ToArray());
        using Socket service = await home.AcceptAsync();
        await using var stream = new NetworkStream(service);
        Assert.AreEqual("the last words", await new StreamReader(stream).ReadToEndAsync().WaitAsync(s_timeout));
        await UntilAsync(() => home.Machine.Server.Tunnels.OpenCount == 0);
    }

    [TestMethod]
    public async Task TheEndOfThePort_LeavesNothing()
    {
        await using Home home = await Home.StartAsync();
        DiagnosticPort port = home.Device.OpenDiagnosticPort(Service);
        await using Stream tool = await ConnectAsync(port);
        using Socket service = await home.AcceptAsync();
        Assert.IsTrue(Exists(port));
        await port.DisposeAsync().AsTask().WaitAsync(s_timeout);
        Assert.IsFalse(Exists(port));
        if (!OperatingSystem.IsWindows()) Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(port.Address)));
        Assert.AreEqual(0, await tool.ReadAsync(new byte[1]).AsTask().WaitAsync(s_timeout));
        Assert.AreEqual(0, await service.ReceiveAsync(new byte[1].AsMemory()).AsTask().WaitAsync(s_timeout));
        await UntilAsync(() => home.Machine.Server.Tunnels.OpenCount == 0);

        // The service lets the next one in.
        await using DiagnosticPort next = home.Device.OpenDiagnosticPort(Service);
        await using Stream nextTool = await ConnectAsync(next);
        (await home.AcceptAsync()).Dispose();
    }

    [TestMethod]
    public async Task AnEndedConnection_LeavesNoCancellationWait()
    {
        using var waits = new DelayTracker();

        // Check the observer too: an infinite delay really is pending until its cancellation.
        using (var stop = new CancellationTokenSource())
        {
            Task delay = Task.Delay(Timeout.Infinite, stop.Token);
            Assert.AreEqual(1, waits.Pending);
            await stop.CancelAsync();
            await delay.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Assert.AreEqual(0, waits.Pending);
        }

        // A service that ends at once, without the other waits of a machine or a tunnel.
        await using var port = new DiagnosticPort($"melody-test-{Guid.NewGuid():N}", static _ => Task.FromResult<Stream?>(new MemoryStream()));
        for (int i = 0; i < 3; i++)
        {
            await using Stream tool = await ConnectAsync(port);
            Assert.AreEqual(0, await tool.ReadAsync(new byte[1]).AsTask().WaitAsync(s_timeout));
            Assert.AreEqual(0, waits.Pending, "The connection has ended, but its cancellation wait lives until the port closes.");
        }
    }

    [TestMethod]
    public async Task OnlyTheUser_CanConnect()
    {
        await using Home home = await Home.StartAsync();
        await using DiagnosticPort port = home.Device.OpenDiagnosticPort(Service);
        Assert.AreEqual($"{port.Address},connect", port.ToolOption);
        if (OperatingSystem.IsWindows())
        {
            Assert.MatchesRegex($@"^{PairedMachine.UniqueName}\.{Service}\.[0-9a-f]{{8}}$", port.Address);
            await using var pipe = new NamedPipeClientStream(".", port.Address, PipeAccessRights.ReadPermissions | PipeAccessRights.ReadWrite, PipeOptions.None, TokenImpersonationLevel.None, HandleInheritability.None);
            await pipe.ConnectAsync(s_timeout, CancellationToken.None);
            using WindowsIdentity user = WindowsIdentity.GetCurrent();
            PipeAccessRule rule = pipe.GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().Single();
            Assert.AreEqual((user.Owner, AccessControlType.Allow), (rule.IdentityReference, rule.AccessControlType));

            // Nobody can guess the name, or have taken it before.
            await using DiagnosticPort other = home.Device.OpenDiagnosticPort(Service);
            Assert.AreNotEqual(port.Address, other.Address);
            MelodyDeviceException error = Assert.ThrowsExactly<MelodyDeviceException>(() => new DiagnosticPort(port.Address, static _ => throw new AssertFailedException("Nobody connects.")));
            Assert.StartsWith($"Another program on this PC has the name '{port.Address}'", error.Message);
        }
        else
        {
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(port.Address));
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(port.Address)!));
        }
    }

    /// <summary>A service of the image starts again without diagnostics, for example after a crash, while the port is open.</summary>
    [TestMethod]
    public async Task ARefusal_EndsTheTool_AndIsTold()
    {
        await using Home home = await Home.StartAsync();
        var errors = new ConcurrentQueue<MelodyDeviceException>();
        await using DiagnosticPort port = home.Device.OpenDiagnosticPort(Service, onError: errors.Enqueue);
        home.Deploy.OpenTunnel = static (_, _) => throw new JsonRpcException(DeployErrorCodes.NoDiagnostics, "It has none.");
        await using (Stream tool = await ConnectAsync(port)) Assert.AreEqual(0, await tool.ReadAsync(new byte[1]).AsTask().WaitAsync(s_timeout));
        Assert.IsTrue(errors.TryDequeue(out MelodyDeviceException? error));
        Assert.AreEqual($"{Service} runs without diagnostics, as every service of the image does.", error.Message);

        home.Deploy.OpenTunnel = static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "It has just ended.");
        await using (Stream tool = await ConnectAsync(port)) Assert.AreEqual(0, await tool.ReadAsync(new byte[1]).AsTask().WaitAsync(s_timeout));
        Assert.IsTrue(errors.TryDequeue(out error));
        Assert.AreEqual("It has just ended.", error.Message);

        // The port is still open.
        home.Connect();
        await using Stream last = await ConnectAsync(port);
        (await home.AcceptAsync()).Dispose();
    }

    [TestMethod]
    public async Task AServiceOfTheImage_StartsAgain_OnlyWhenItMay()
    {
        await using Home home = await Home.StartAsync();
        Assert.IsTrue(await home.Device.HasDiagnosticsAsync(Service));
        Assert.IsFalse(await home.Device.EnsureDiagnosticsAsync(Service, canRestart: true));
        Assert.IsEmpty(home.Deploy.Restarted);

        home.Deploy.OpenTunnel = static (_, _) => throw new JsonRpcException(DeployErrorCodes.NoDiagnostics, "It has none.");
        Assert.IsFalse(await home.Device.HasDiagnosticsAsync(Service));
        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => home.Device.EnsureDiagnosticsAsync(Service, canRestart: false));
        Assert.Contains("'--restart'", error.NextStep);
        Assert.IsEmpty(home.Deploy.Restarted);

        // It changes the machine.
        IDevlink devlink = home.Device.Open<IDevlink>();
        await devlink.ClaimAsync("somebody", 5);
        error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => home.Device.EnsureDiagnosticsAsync(Service, canRestart: true));
        Assert.StartsWith($"{PairedMachine.UniqueName} is used by somebody", error.Message);
        Assert.IsEmpty(home.Deploy.Restarted);
        await devlink.ReleaseAsync("somebody");
        Assert.IsTrue(await home.Device.EnsureDiagnosticsAsync(Service, canRestart: true));
        Assert.AreEqual(Service, home.Deploy.Restarted.Single());
        Assert.IsNotNull((await devlink.GetDeviceAsync()).Claim);

        // Somebody deploys something, which is no failure of the service.
        home.Deploy.OnRestart = static () => throw new JsonRpcException(DeployErrorCodes.Busy, "Deployment 7 of test.other by somebody runs.");
        Assert.AreEqual(DeployErrorCodes.Busy, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => home.Device.EnsureDiagnosticsAsync(Service, canRestart: true))).Code);
        home.Deploy.OnRestart = static () => throw new JsonRpcException(DeployErrorCodes.StartFailed, "It is broken.");
        error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => home.Device.EnsureDiagnosticsAsync(Service, canRestart: true));
        Assert.AreEqual($"{Service} was not started with diagnostics: It is broken.", error.Message);
    }

    /// <summary>Connects as a tool of .NET does.</summary>
    private static async Task<Stream> ConnectAsync(DiagnosticPort port)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", port.Address, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(s_timeout, CancellationToken.None);
            return pipe;
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(port.Address));
        return new NetworkStream(socket, ownsSocket: true);
    }

    private static bool Exists(DiagnosticPort port) => OperatingSystem.IsWindows() ? Directory.EnumerateFiles(@"\\.\pipe\", port.Address).Any() : File.Exists(port.Address);

    private static async Task UntilAsync(Func<bool> condition)
    {
        long start = Stopwatch.GetTimestamp();
        while (!condition())
        {
            Assert.IsLessThan(s_timeout, Stopwatch.GetElapsedTime(start));
            await Task.Delay(10);
        }
    }

    /// <summary>Observes the lifetime of delays in this test, without inspecting private fields of the runtime or measuring memory.</summary>
    private sealed class DelayTracker : EventListener
    {
        private static readonly AsyncLocal<DelayTracker?> s_current = new();
        private readonly Lock _gate = new();
        private readonly HashSet<int> _pending = [];

        internal DelayTracker() => s_current.Value = this;

        internal int Pending
        {
            get { lock (_gate) return _pending.Count; }
        }

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Threading.Tasks.TplEventSource") EnableEvents(eventSource, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.Payload is not { Count: > 0 } payload || payload[0] is not int id) return;
            lock (_gate)
            {
                if (eventData.EventName == "TraceOperationBegin" && payload.Count > 1 && payload[1] is "Task.Delay" && s_current.Value == this) _pending.Add(id);
                else if (eventData.EventName == "TraceOperationEnd") _pending.Remove(id);
            }
        }

        public override void Dispose()
        {
            s_current.Value = null;
            base.Dispose();
        }
    }

    /// <summary>A machine whose service takes each connection.</summary>
    private sealed class Home : IAsyncDisposable
    {
        private readonly ConcurrentQueue<Socket> _services = [];
        private readonly SemaphoreSlim _count = new(0);

        private Home(PairedMachine machine, FakeDeploy deploy) => (Machine, Deploy) = (machine, deploy);

        public PairedMachine Machine { get; }

        public FakeDeploy Deploy { get; }

        public MelodyDevice Device => Machine.Device;

        public static async Task<Home> StartAsync()
        {
            var log = new FakeLog();
            var deploy = new FakeDeploy();
            var home = new Home(await PairedMachine.StartAsync(PairedMachine.UniqueName, log, new FakeServices(log), deploy), deploy);
            home.Connect();
            return home;
        }

        /// <summary>Lets the service take connections.</summary>
        public void Connect() => Deploy.OpenTunnel = async (_, _) =>
        {
            (Socket service, Socket own) = await PairedMachine.CreateSocketPairAsync();
            _services.Enqueue(service);
            _count.Release();
            return PairedMachine.CreateDescriptor(own);
        };

        /// <summary>Gets the side of the service of the next connection.</summary>
        public async Task<Socket> AcceptAsync()
        {
            Assert.IsTrue(await _count.WaitAsync(s_timeout));
            Assert.IsTrue(_services.TryDequeue(out Socket? service));
            return service;
        }

        public async ValueTask DisposeAsync()
        {
            await Machine.DisposeAsync();
            while (_services.TryDequeue(out Socket? service)) service.Dispose();
            _count.Dispose();
        }
    }
}
