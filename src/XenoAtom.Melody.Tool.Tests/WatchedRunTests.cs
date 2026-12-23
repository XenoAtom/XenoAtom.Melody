// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Remote.Tests;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary><c>melody run</c> as <c>dotnet watch</c> starts it, between a socket for <c>dotnet watch</c> and one for the agent in the service.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time, and what dotnet watch says is in the environment.
public sealed class WatchedRunTests
{
    private const string Key = "MIIB";

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    public required TestContext TestContext { get; init; }

    [TestMethod]
    public void TheVariables_AreRead()
    {
        string agent = OperatingSystem.IsWindows() ? @"C:\sdk\agent.dll" : "/sdk/agent.dll";
        Assert.IsNull(Find([]));
        Assert.IsNull(Find([("DOTNET_STARTUP_HOOKS", agent)]), "It is the hook of the developer.");
        Assert.AreEqual(new DotnetWatch(null, null), Find([("DOTNET_WATCH", "1"), ("DOTNET_STARTUP_HOOKS", agent)]));

        // `dotnet watch` listens only on 127.0.0.1, and `localhost` can be another address.
        var expected = new DotnetWatch(new HotReloadAgent(agent, Key), new IPEndPoint(IPAddress.Loopback, 5123));
        Assert.AreEqual(expected, Find(Create("ws://localhost:5123", agent)));
        Assert.AreEqual(expected, Find(Create("ws://127.0.0.1:5123/", $"{agent}{Path.PathSeparator}/own/hook.dll")));
        foreach (string endPoint in new[] { "a pipe", "wss://localhost:5123", "http://localhost:5123", "ws://example.com:5123", "ws://10.0.0.1:5123" }) AssertUnknown(Create(endPoint, agent));
        AssertUnknown(Create("ws://localhost:5123", "agent.dll"));
        AssertUnknown(Create("ws://localhost:5123", agent)[..^1]);

        static DotnetWatch? Find((string Name, string Value)[] variables) => DotnetWatch.Find(name => variables.FirstOrDefault(variable => variable.Name == name).Value);

        static (string, string)[] Create(string endPoint, string hooks) =>
            [("DOTNET_WATCH", "1"), ("DOTNET_STARTUP_HOOKS", hooks), ("DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT", endPoint), ("DOTNET_WATCH_HOTRELOAD_WEBSOCKET_KEY", Key)];

        static void AssertUnknown((string, string)[] variables) => Assert.Contains("--no-hot-reload", Assert.ThrowsExactly<MelodyDeviceException>(() => Find(variables)).NextStep);
    }

    [TestMethod]
    public async Task TheAgent_IsConnectedWithDotnetWatch()
    {
        await using Session session = await Session.StartAsync(TestContext.CancellationToken);
        await session.Deployed;
        DeploymentRequest request = session.Home.Deploy.Requests.Single();
        Assert.AreEqual(new DevelopmentLaunch(HotReload: new HotReloadSettings("hot-reload/agent.dll", Key)), request.Launch);
        Assert.AreEqual(12, request.Files.Single(static file => file.Path == "hot-reload/agent.dll").Length);
        Assert.AreEqual(new TunnelRequest(TunnelKind.HotReload, "test.sample"), session.Home.Deploy.Tunnels.Single());

        await AssertSendsAsync(session.Agent!, session.Watcher!, "from the agent"u8.ToArray());
        await AssertSendsAsync(session.Watcher!, session.Agent!, "from dotnet watch"u8.ToArray());

        // The next version, or the end of `dotnet watch`: both look the same.
        await session.Stop.CancelAsync();
        (int exitCode, _, string error) = await session.Run.WaitAsync(s_timeout);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual((1, 15), session.Home.Deploy.RemovedLater.Single());
        Assert.IsEmpty(session.Home.Deploy.RemovedDeployments);
        Assert.EndsWith("The installed version of test.sample is back in 15 seconds, unless another one is deployed.", error);
        Assert.IsNull((await session.Home.Machine.Device.Open<IDevlink>().GetDeviceAsync()).Claim);
        Assert.AreEqual(0, await session.Agent!.ReceiveAsync(new byte[1]).WaitAsync(s_timeout), "The service has still a connection.");
    }

    [TestMethod]
    public async Task TheEndOfTheProcess_EndsTheCommand()
    {
        await using Session session = await Session.StartAsync(TestContext.CancellationToken);
        await session.Deployed;
        await session.Agent!.SendAsync("the last words"u8.ToArray());
        session.Agent.Dispose();
        (int exitCode, _, string error) = await session.Run.WaitAsync(s_timeout);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("The process of test.sample has ended.", error);
        Assert.AreEqual((1, 600), session.Home.Deploy.RemovedLater.Single());
        await using var stream = new NetworkStream(session.Watcher!);
        Assert.AreEqual("the last words", await new StreamReader(stream).ReadToEndAsync().WaitAsync(s_timeout));
    }

    [TestMethod]
    [DataRow(null, "test.sample has ended.", DisplayName = "It has done its work")]
    [DataRow("It has crashed.", "test.sample has failed: It has crashed.", DisplayName = "It crashes")]
    public async Task TheEndOfAnApp_EndsTheCommand(string? failure, string text)
    {
        await using Session session = await Session.StartAsync(TestContext.CancellationToken, static session => session.Home.Services.Sample = (ServiceState.Ready, null), kind: "app");
        await session.Deployed;

        // System sees the end of the process after that of its connection, and the log stores the last message after both.
        session.Agent!.Dispose();
        session.Home.Services.Sample = (ServiceState.Stopped, failure);
        session.Home.Log.Add("test.sample", "Goodbye");
        (int exitCode, string output, string error) = await session.Run.WaitAsync(s_timeout);
        Assert.AreEqual(failure is null ? 0 : 1, exitCode);
        Assert.EndsWith("test.sample  Goodbye", output);
        Assert.Contains(text, error);
        Assert.AreEqual((1, 600), session.Home.Deploy.RemovedLater.Single());
    }

    /// <summary>System starts an app of the target again after a failure.</summary>
    [TestMethod]
    public async Task AnAppThatComesBack_RunsWithoutHotReload()
    {
        await using Session session = await Session.StartAsync(TestContext.CancellationToken, static session => session.Home.Services.Sample = (ServiceState.Ready, null), kind: "app");
        await session.Deployed;
        session.Home.Services.Sample = (ServiceState.Starting, "It has crashed.");
        session.Agent!.Dispose();
        (int exitCode, _, string error) = await session.Run.WaitAsync(s_timeout);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("The process of test.sample has ended: It has crashed. The next one runs without Hot Reload.", error);
    }

    [TestMethod]
    public async Task ADotnetWatchThatGoesAway_EndsTheCommand()
    {
        await using Session session = await Session.StartAsync(TestContext.CancellationToken);
        await session.Deployed;
        session.Watcher!.Dispose();
        (int exitCode, _, string error) = await session.Run.WaitAsync(s_timeout);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("test.sample runs without Hot Reload: 'dotnet watch' has closed it.", error);
        Assert.AreEqual(0, await session.Agent!.ReceiveAsync(new byte[1]).WaitAsync(s_timeout));
    }

    /// <summary><c>dotnet watch</c> would wait for the agent for ever, and no change would reach the service.</summary>
    [TestMethod]
    public async Task AServiceWithoutItsAgent_EndsTheCommand()
    {
        await using Session session = await Session.StartAsync(TestContext.CancellationToken, static session =>
        {
            session.Home.Deploy.Watch = static _ => FakeDeploy.WatchSuccess();
            session.Home.Deploy.OpenTunnel = static async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return null!;
            };
        });
        (int exitCode, _, string error) = await session.Run.WaitAsync(s_timeout);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("test.sample runs without Hot Reload: its agent has not connected in time.", error);
        Assert.AreEqual((1, 600), session.Home.Deploy.RemovedLater.Single());
    }

    [TestMethod]
    public async Task ATunnel_IsAskedForAgain_UnlessItIsRefused()
    {
        await using ToolHome home = await ToolHome.StartAsync();
        home.Deploy.OpenTunnel = (_, _) => throw (home.Deploy.Tunnels.Count < 3
            ? new JsonRpcException(JsonRpcErrorCodes.Unavailable, "melody.devlink is stopping.")
            : new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "The machine has no such tunnel."));
        await using HotReloadLink link = HotReloadLink.Start(home.Machine.Device, "test.sample", new IPEndPoint(IPAddress.Loopback, 9));
        Assert.AreEqual("The machine has no such tunnel.", await link.Ended.WaitAsync(s_timeout));
        Assert.HasCount(3, home.Deploy.Tunnels);
        Assert.IsFalse(link.Connected.IsCompleted);
    }

    /// <summary><c>dotnet watch</c> kills the command after 5 seconds, and a deployment can take longer.</summary>
    [TestMethod]
    public async Task TheEnd_DoesNotWaitForTheDeployment()
    {
        var watching = new TaskCompletionSource();
        await using Session session = await Session.StartAsync(TestContext.CancellationToken, session => session.Home.Deploy.Watch = WatchAsync);
        await watching.Task.WaitAsync(s_timeout);
        await session.Stop.CancelAsync();
        (int exitCode, _, _) = await session.Run.WaitAsync(s_timeout);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual((1, 15), session.Home.Deploy.RemovedLater.Single());

        async IAsyncEnumerable<DeploymentState> WatchAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return FakeDeploy.Create(DeploymentResult.Running, "starting");
            watching.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }

    [TestMethod]
    public async Task AMachineThatIsBusy_IsAskedAgain()
    {
        int attempts = 0;
        await using Session session = await Session.StartAsync(TestContext.CancellationToken, session => session.Home.Deploy.OnStart = () =>
        {
            if (++attempts <= 2) throw new JsonRpcException(DeployErrorCodes.Busy, "Deployment 7 of sample.other by ada runs.");
        });
        await session.Deployed;
        await session.Stop.CancelAsync();
        (int exitCode, _, string error) = await session.Run.WaitAsync(s_timeout);
        Assert.AreEqual(0, exitCode);
        Assert.AreEqual(3, attempts);
        Assert.HasCount(2, error.Split("Deployment 7 of sample.other by ada runs."), "It tells it once.");
    }

    [TestMethod]
    public async Task AFailedDeployment_ShowsEachMessageOnce()
    {
        await using Session session = await Session.StartAsync(TestContext.CancellationToken, static session => session.Home.Deploy.Watch = _ => WatchAsync(session));
        (int exitCode, string output, _) = await session.Run.WaitAsync(s_timeout);
        Assert.AreEqual(1, exitCode);
        Assert.HasCount(2, output.Split("It is shown before the end."));
        Assert.HasCount(2, output.Split("It comes with the end."));
        Assert.AreEqual((1, 600), session.Home.Deploy.RemovedLater.Single(), "The version before can be from the PC too.");

        static async IAsyncEnumerable<DeploymentState> WatchAsync(Session session)
        {
            yield return FakeDeploy.Create(DeploymentResult.Running, "starting");
            session.Home.Log.Add("test.sample", "It is shown before the end.");
            LogEntry[] entries = await session.Home.Log.QueryAsync(new LogQuery(), default).ToArrayAsync();
            while (!session.Output.Contains("It is shown before the end.", StringComparison.Ordinal)) await Task.Delay(10);
            yield return FakeDeploy.Create(DeploymentResult.Undone, "undoing") with { Error = "It has ended.", Messages = [.. entries, entries[^1] with { Id = 1000, Text = "It comes with the end." }] };
        }
    }

    [TestMethod]
    public async Task AVersionThatStays_IsTold()
    {
        await using Session session = await Session.StartAsync(TestContext.CancellationToken, static session => session.Home.Deploy.OnRemoveLater = static () => throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "Remove it now."));
        await session.Deployed;
        await session.Stop.CancelAsync();
        (_, _, string error) = await session.Run.WaitAsync(s_timeout);
        Assert.EndsWith("test.sample stays as it is: Remove it now. 'melody undeploy test.sample' brings the installed version back.", error);
    }

    private static async Task AssertSendsAsync(Socket from, Socket to, byte[] bytes)
    {
        await from.SendAsync(bytes);
        byte[] received = new byte[bytes.Length];
        await using var stream = new NetworkStream(to);
        await stream.ReadExactlyAsync(received).AsTask().WaitAsync(s_timeout);
        CollectionAssert.AreEqual(bytes, received);
    }

    /// <summary>One run of the command. The variables are those of <c>dotnet watch</c> until its end.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly List<(string Name, string? Value)> _previous = [];
        private readonly LockedWriter _output = new(), _error = new();

        /// <summary>The port on which <c>dotnet watch</c> waits for the agent.</summary>
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        internal required ToolHome Home { get; init; }

        internal required CancellationTokenSource Stop { get; init; }

        /// <summary>Gets what ends when the command has told that the service is ready. The machine knows it earlier, and a command that is stopped between the two does not wait for the news.</summary>
        internal Task Deployed => WaitUntilReadyAsync();

        /// <summary>Gets the connection of the agent in the service.</summary>
        internal Socket? Agent { get; private set; }

        /// <summary>Gets the connection of <c>dotnet watch</c>.</summary>
        internal Socket? Watcher { get; private set; }

        internal Task<(int ExitCode, string Output, string Error)> Run { get; private set; } = null!;

        internal string Output => _output.ToString();

        internal static async Task<Session> StartAsync(CancellationToken cancellationToken, Action<Session>? prepare = null, string kind = "service")
        {
            var session = new Session { Home = await ToolHome.StartAsync(), Stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) };
            session._listener.Start();
            string folder = FakeDeploy.CreateService(session.Home.Machine, kind), agent = Path.Combine(session.Home.Machine.Folder, "agent.dll");
            await File.WriteAllTextAsync(agent, "changes code", cancellationToken);
            session.Set("DOTNET_WATCH", "1");
            session.Set("DOTNET_STARTUP_HOOKS", agent);
            session.Set("DOTNET_WATCH_HOTRELOAD_WEBSOCKET_ENDPOINT", $"ws://localhost:{((IPEndPoint)session._listener.LocalEndpoint).Port}");
            session.Set("DOTNET_WATCH_HOTRELOAD_WEBSOCKET_KEY", Key);
            session.Home.Deploy.OpenTunnel = async (_, _) =>
            {
                (session.Agent, Socket end) = await PairedMachine.CreateSocketPairAsync();
                return PairedMachine.CreateDescriptor(end);
            };
            session.Home.Deploy.Watch = _ => session.WatchAsync();
            prepare?.Invoke(session);
            session.Run = Task.Run(async () =>
            {
                int exitCode = await MelodyTool.RunAsync(["run", Path.Combine(folder, "Sample.dll")], session._output, session._error, session.Stop.Token);
                return (exitCode, session._output.ToString().TrimEnd(), session._error.ToString().TrimEnd());
            }, CancellationToken.None);
            return session;
        }

        public async ValueTask DisposeAsync()
        {
            await Stop.CancelAsync();
            await Run.WaitAsync(s_timeout);
            Console.WriteLine($"{_output}\n{_error}");
            foreach ((string name, string? value) in _previous) Environment.SetEnvironmentVariable(name, value);
            _listener.Dispose();
            Agent?.Dispose();
            Watcher?.Dispose();
            Stop.Dispose();
            await Home.DisposeAsync();
        }

        /// <summary>As in a machine, the service is ready after its agent and <c>dotnet watch</c> have talked to each other.</summary>
        private async IAsyncEnumerable<DeploymentState> WatchAsync()
        {
            yield return FakeDeploy.Create(DeploymentResult.Running, "starting");
            Watcher = await _listener.AcceptSocketAsync();
            await AssertSendsAsync(Agent!, Watcher, "hello"u8.ToArray());
            yield return FakeDeploy.Create(DeploymentResult.Done, "watching") with { ReadyAfter = TimeSpan.FromSeconds(0.25) };
        }

        private async Task WaitUntilReadyAsync()
        {
            for (long end = Environment.TickCount64 + (long)s_timeout.TotalMilliseconds; !_error.ToString().Contains("test.sample was ready after", StringComparison.Ordinal); await Task.Delay(10))
                Assert.IsLessThan(end, Environment.TickCount64, $"The service is not ready:\n{_error}");
        }

        private void Set(string name, string value)
        {
            _previous.Add((name, Environment.GetEnvironmentVariable(name)));
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    /// <summary>A text that a test can read while the command writes it.</summary>
    private sealed class LockedWriter : StringWriter
    {
        private readonly Lock _gate = new();

        public override void Write(string? value)
        {
            lock (_gate) base.Write(value);
        }

        public override void WriteLine(string? value) => Write($"{value}\n");

        public override string ToString()
        {
            lock (_gate) return base.ToString();
        }
    }
}
