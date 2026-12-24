// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>
/// A machine whose services can be deployed: the real manager, broker and files, with processes, a clock and a PID 1 of the test. The developer calls it over a connection, as the PC does. The
/// files are copied on other threads, so a test waits for a step before it moves the clock.
/// </summary>
internal sealed class DeploymentMachine : IAsyncDisposable, IDeploymentMachine
{
    internal const string Clock = "sample.clock", LogId = "sample.log", Network = "melody.network", Devlink = "melody.devlink", Hello = "sample.hello", Viewer = "sample.viewer", Panel = "sample.panel";

    /// <summary>Only for a test that fails, as <see cref="ManagerHarness.Timeout"/>.</summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly BrokerClient s_developer = new("melody.devlink", 0, null);

    private readonly ServiceLoop _clients = ServiceLoop.Start("clients");
    private readonly TestSockets _sockets = TestSockets.Create(isReal: false);
    private readonly ConnectionBroker _broker;
    private readonly List<JsonRpcConnection> _connections = [];

    private DeploymentMachine(DeploymentFolders folders, string generation, TimeSpan uptime, string? refusal)
    {
        Folders = folders;
        BootPlanResult image = BuildImage();
        Image = new DeploymentPlan(image.Plan!, image.Policy!, null);
        Harness = new ManagerHarness(image.Plan!, new FixedRandom(0.5), image.Policy);
        Harness.Time.MoveToNext(uptime);
        _broker = new ConnectionBroker(Harness.Manager, _sockets, Harness.Time);
        Gate = new ChangeGate(Harness.Manager.Loop);
        Deployments = new DeploymentManager(Harness.Manager, folders.CreateStorage(), this, Gate, generation, folders.Run, Harness.Time) { Refusal = refusal };
    }

    internal DeploymentFolders Folders { get; }

    /// <summary>Gets the plan of the image, without packages.</summary>
    internal DeploymentPlan Image { get; }

    internal ManagerHarness Harness { get; }

    internal DeploymentManager Deployments { get; }

    /// <summary>Gets what lets one change run at a time.</summary>
    internal ChangeGate Gate { get; }

    /// <summary>Gets the developer over a connection.</summary>
    internal IDeploy Developer { get; private set; } = null!;

    /// <summary>Gets the messages of the log.</summary>
    internal List<LogEntry> Messages { get; } = [];

    /// <summary>Gets or sets the id of the crash report.</summary>
    internal Func<string, Task<string?>> OnCrashReport { get; set; } = static _ => Task.FromResult<string?>(null);

    /// <summary>Gets the generations for which PID 1 was asked.</summary>
    internal List<string> Started { get; } = [];

    /// <summary>Gets or sets the answer of PID 1.</summary>
    internal Func<Task> OnStartGeneration { get; set; } = static () => Task.CompletedTask;

    /// <summary>Gets or sets what changes a file while it is opened.</summary>
    internal Func<byte[], Stream> OnOpen { get; set; } = static content => new MemoryStream(content, writable: false);

    /// <summary>Gets or sets a pending file open, for testing cancellation.</summary>
    internal Func<CancellationToken, Task<Stream>>? OnOpenAsync { get; set; }

    /// <summary>Starts System with the target of the image.</summary>
    /// <param name="folders">The folders of the machine, which can be those of a System before.</param>
    /// <param name="generation">The generation of this System.</param>
    /// <param name="prepare">Changes the processes before the first one starts.</param>
    /// <param name="uptime">The time since the start of the kernel, in seconds.</param>
    /// <param name="refusal">Why nothing can be deployed, or <see langword="null"/>.</param>
    /// <param name="compiler">Compiles System on the machine, or <see langword="null"/>.</param>
    internal static async Task<DeploymentMachine> StartAsync(DeploymentFolders folders, string generation = "image", Action<FakeProcess>? prepare = null, double uptime = 3, string? refusal = null, SystemCompiler? compiler = null)
    {
        var machine = new DeploymentMachine(folders, generation, TimeSpan.FromSeconds(uptime), refusal);
        machine.Harness.Launcher.Prepare = prepare;
        await machine.Harness.RunAsync(manager =>
        {
            machine._broker.Provide<IDeploy>(machine.Deployments);
            if (compiler is not null) machine._broker.Provide<ISelfHost>(new SelfHostService(compiler, ((IDeploymentMachine)machine).OpenFileAsync, machine.Gate, (id, by) => machine.Started.Add($"{id} for {by}")));
            manager.StartTarget("test");
            machine.Deployments.Start();
        });
        machine.Connect();
        return machine;
    }

    /// <summary>Opens another connection, as after the loss of the one before.</summary>
    internal JsonRpcConnection Connect()
    {
        JsonRpcConnection connection = Open("melody.deploy");
        Developer = connection.GetClient<IDeploy>();
        return connection;
    }

    /// <summary>Opens a contract of System for the developer, or for a service that may call every contract.</summary>
    internal JsonRpcConnection Open(string contract, string? client = null)
    {
        (IJsonRpcTransport own, OwnedFd end) = _sockets.CreatePair(_clients, maxAttachments: 1);
        var connection = new JsonRpcConnection(own);
        _connections.Add(connection);
        connection.Start();
        BrokerClient caller = client is null ? s_developer : new BrokerClient(client, 908, null);
        Harness.Manager.Loop.Post(_ => _broker.Open(caller, contract, 1, end), null);
        return connection;
    }

    /// <summary>Offers another contract of System.</summary>
    internal Task ProvideAsync<T>(T service) where T : class => Harness.RunAsync(_ => _broker.Provide(service));

    /// <summary>Describes a version of a service of the image, or of another one, and stores its files.</summary>
    internal DeploymentRequest CreateRequest(string id, Func<ServiceManifest, ServiceManifest>? change = null)
    {
        ServiceManifest manifest = (CreateServices().SingleOrDefault(service => service.Id == id) ?? ManagerHarness.Service(id)).Manifest with { Version = "2.0.0" };
        return new DeploymentRequest(DeploymentKind.Service, id, [Folders.Store("service.json", (change?.Invoke(manifest) ?? manifest).ToJson()), Folders.Store("Test.dll", $"code of {id}"), Folders.Store("de/Test.resources.dll", "text")], "the test");
    }

    /// <summary>Deploys a version of a service that works, up to the end or up to a step.</summary>
    internal async Task<int> DeployAsync(string id, string? step = null, Func<ServiceManifest, ServiceManifest>? change = null)
    {
        int number = await Developer.StartAsync(CreateRequest(id, change)).WaitAsync(Timeout);
        await UntilAsync(number, step ?? "watching");
        if (step is null)
        {
            await Harness.AdvanceAsync(3);
            await GetResultAsync(number);
        }
        return number;
    }

    internal async Task<DeploymentState> GetStateAsync(int number)
    {
        await foreach (DeploymentState state in Developer.WatchAsync(number)) return state;
        throw new AssertFailedException("The stream has no state.");
    }

    /// <summary>Waits until a deployment has a step, or has ended.</summary>
    internal async Task<DeploymentState> UntilAsync(int number, string step)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        await foreach (DeploymentState state in Developer.WatchAsync(number, timeout.Token))
        {
            Assert.AreEqual(state is { Step: "waiting for the PC", Result: DeploymentResult.Running }, state.NeedsConfirmation);
            if (state.Step == step && state.Result == DeploymentResult.Running)
            {
                await Harness.SettleAsync();
                return state;
            }
            Assert.AreEqual(DeploymentResult.Running, state.Result, $"It has ended before the step {step}: {state.Error}");
        }
        throw new AssertFailedException($"There was no step {step}.");
    }

    /// <summary>Waits for the end of a deployment.</summary>
    internal async Task<DeploymentState> GetResultAsync(int number)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        DeploymentState? last = null;
        await foreach (DeploymentState state in Developer.WatchAsync(number, timeout.Token)) last = state;
        Assert.AreNotEqual(DeploymentResult.Running, last!.Result);
        Assert.IsFalse(last.NeedsConfirmation);
        await Harness.SettleAsync();
        return last;
    }

    internal async Task<DeploymentState> AssertUndoneAsync(int number, string error)
    {
        DeploymentState state = await GetResultAsync(number);
        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        StringAssert.Contains(state.Error, error);
        return state;
    }

    internal void AddMessage(string component, string text) => Messages.Add(new LogEntry(Messages.Count + 1, Harness.Time.GetUtcNow(), Harness.Time.SinceBoot, LogLevel.Info, component, 1, "test", 0, text, null));

    /// <summary>Gets the folders of the deployed services that are there.</summary>
    internal string[] GetServiceFolders() =>
        Directory.Exists(Folders.Services) ? [.. Directory.GetDirectories(Folders.Services).SelectMany(Directory.GetDirectories).Select(path => Path.GetRelativePath(Folders.Services, path).Replace('\\', '/')).Order(StringComparer.Ordinal)] : [];

    public async ValueTask DisposeAsync()
    {
        foreach (JsonRpcConnection connection in _connections) await connection.CloseAsync();
        await Harness.RunAsync(_ => _broker.Dispose());
        await Harness.DisposeAsync();
        _clients.Stop();
        await _clients.Ended;
    }

    Task<Stream> IDeploymentMachine.OpenFileAsync(string sha256, CancellationToken cancellationToken)
    {
        Harness.Launcher.Check(Harness.Manager.Loop.IsCurrent, "OpenFileAsync is not on the loop.");
        if (OnOpenAsync is not null) return OnOpenAsync(cancellationToken);
        return Folders.Stored.TryGetValue(sha256, out byte[]? content) ? Task.FromResult(OnOpen(content)) : Task.FromException<Stream>(new JsonRpcException(JsonRpcErrorCodes.NotFound, "The machine does not have it."));
    }

    internal Func<Task<LogEntry[]>>? OnMessages { get; set; }

    Task<LogEntry[]> IDeploymentMachine.GetMessagesAsync(string component, TimeSpan since, CancellationToken cancellationToken) =>
        OnMessages?.Invoke() ?? Task.FromResult(Messages.Where(message => message.Component == component).ToArray());

    Task<string?> IDeploymentMachine.FindCrashReportAsync(string component, TimeSpan since, CancellationToken cancellationToken) => OnCrashReport(component);

    Task IDeploymentMachine.StartGenerationAsync(string generation)
    {
        Started.Add(generation);
        return OnStartGeneration();
    }

    /// <summary>Lets a process fail at its start.</summary>
    internal static void Break(FakeProcess process, string reason) => process.OnStart = () =>
    {
        process.End(exitCode: 1);
        return FakeProcess.Fail(reason);
    };

    /// <summary>The same for a version that was deployed.</summary>
    internal static void BreakDeployed(FakeProcess process, string reason)
    {
        if (IsDeployed(process)) Break(process, reason);
    }

    internal static bool IsDeployed(FakeProcess process) => process.Path.Contains("/run/dev/", StringComparison.Ordinal);

    private static ServiceEntry[] CreateServices() =>
    [
        TestSettings.AddTo(ManagerHarness.Service(Clock, uses: [LogId], start: ServiceStart.Boot), Clock, SettingRisk.LosesScreen),
        ManagerHarness.Service(LogId),
        ManagerHarness.Service(Network, start: ServiceStart.Boot),
        ManagerHarness.Service(Devlink, sets: ["melody.reachable"], start: ServiceStart.Boot),
        ManagerHarness.App(Viewer),
        ManagerHarness.App(Panel),
    ];

    private static BootPlanResult BuildImage()
    {
        ServiceEntry[] services = CreateServices();
        var image = new ImageDeclaration
        {
            IsDevelopment = true,
            Targets = [new ImageTarget("test", [Clock, Network, Devlink, Panel]) { Required = [Network], IsDefault = true }],
            Grants = [.. services.Select(static (service, i) => new ServiceRule { Id = service.Id, Uid = service.Id switch { Viewer => 980, Panel => 981, _ => 990 + i }, Contracts = service.Id == Clock ? [LogId] : [] })],
        };
        BootPlanResult result = BootPlanBuilder.Build(image, services);
        Assert.IsEmpty(result.Errors);
        return result;
    }
}
