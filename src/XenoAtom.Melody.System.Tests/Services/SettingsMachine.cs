// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>
/// A machine with one service that has settings: the real manager, broker, gate and files, with processes and a clock of the test. Clients call <c>melody.settings</c> over a connection.
/// </summary>
internal sealed class SettingsMachine : IAsyncDisposable
{
    internal const string Clock = "sample.clock", Display = "sample.clock.display";

    private readonly ServiceLoop _clients = ServiceLoop.Start("clients");
    private readonly TestSockets _sockets = TestSockets.Create(isReal: false);
    private readonly List<JsonRpcConnection> _connections = [];
    private readonly BrokerClient _devlink = new("melody.devlink", 908, null);
    private readonly bool _allowsPasswords;
    private ISettings? _reader, _editor;

    // The services that call melody.settings, with what the image grants to them. They never run here.
    private readonly Dictionary<string, string[]> _granted = new(StringComparer.Ordinal)
    {
        ["melody.devlink"] = [ServiceRule.AllContracts],
        ["sample.editor"] = ["read", "change"],
        ["sample.other"] = ["read", "change"],
        ["sample.asker"] = ["read", "propose"],
        ["sample.all"] = ["read", "propose", "change"],
    };

    internal SettingsMachine(string folder, string image = "{}", params BootSetting[] commandLine) : this(folder, image, false, commandLine)
    {
    }

    /// <summary>Creates the machine. No service runs yet.</summary>
    /// <param name="folder">The folder of the test for the files.</param>
    /// <param name="image">What the image sets for the group <see cref="Clock"/>.</param>
    /// <param name="hasDisplay">Whether the service has the group <see cref="Display"/> too.</param>
    /// <param name="commandLine">What the kernel command line sets.</param>
    /// <param name="risk">The risk of the group <see cref="Clock"/>.</param>
    /// <param name="members">The settings of the group <see cref="Clock"/>, or <see langword="null"/> for the usual ones.</param>
    /// <param name="mode">Whether the values of this machine count.</param>
    /// <param name="id">Another id of the service, which is then the name of its group too.</param>
    /// <param name="system">Uses the settings of the machine itself, or <see langword="null"/> without them. They are the first group then.</param>
    /// <param name="allowsPasswords">Whether the image allows the service to have passwords.</param>
    /// <param name="isLive">Whether the service uses other values of the group <see cref="Clock"/> while it runs.</param>
    internal SettingsMachine(string folder, string image = "{}", bool hasDisplay = false, BootSetting[]? commandLine = null, SettingRisk risk = SettingRisk.None, string? members = null, SettingsMode mode = SettingsMode.Normal, string id = Clock, MachineService? system = null, bool allowsPasswords = true, bool isLive = false)
    {
        _allowsPasswords = allowsPasswords;
        Root = Path.Combine(folder, "state", "settings");
        ServiceEntry service = ManagerHarness.Service(id);
        members ??= $"{TestSettings.Zone}, {TestSettings.Place}, {TestSettings.Cards}";
        var groups = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal) { [id] = TestSettings.Json(TestSettings.Schema(id, members, risk, isLive)) };
        if (hasDisplay) groups.Add(Display, TestSettings.Json(TestSettings.Schema(Display, TestSettings.Place)));
        service = service with { Manifest = service.Manifest with { Settings = groups }, Settings = new(StringComparer.Ordinal) { [id] = TestSettings.Json(image) } };
        (BootPlan plan, ServicePolicy policy) = CreatePlan(service);
        Harness = new ManagerHarness(plan, new FixedRandom(0.5), policy);
        Broker = new ConnectionBroker(Harness.Manager, _sockets, Harness.Time);
        Gate = new ChangeGate(Harness.Manager.Loop);
        Settings = new SettingsManager(Harness.Manager, Gate, _ => Owner, commandLine ?? [], new SettingsStore(Root, Harness.Time, step => OnSave?.Invoke(step)), Root + ".json", Harness.Time, system)
        {
            Mode = mode,
            FindTrial = () => FindTrial(),
        };
        Harness.Manager.GetSettings = Settings.GetForStartAsync;
        Harness.Launcher.Created = process =>
        {
            process.OnCheckSettings = (group, values) =>
            {
                Checks.Add(values);
                return Task.FromResult(Check(group, values));
            };
            process.OnReplaceSettings = (_, values) =>
            {
                Conversions.Add(values);
                return Replace(process, values);
            };
        };
        Broker.Provide<ISettings>(Settings);
        if (system is not null) Broker.Provide<IMachine>(system);
        Broker.PcRemoved += Settings.ExpireQuestionsOf;
    }

    /// <summary>Another version of a service that calls <c>melody.settings</c> gets other permissions, or the service goes away.</summary>
    internal Task GrantAsync(string client, params string[]? permissions) => Harness.RunAsync(manager =>
    {
        if (permissions is null) _granted.Remove(client);
        else _granted[client] = permissions;
        (BootPlan plan, ServicePolicy policy) = CreatePlan(manager.Plan.Services[0]);
        manager.ChangePlan(plan, policy);
    });

    private (BootPlan Plan, ServicePolicy Policy) CreatePlan(ServiceEntry service)
    {
        string id = service.Id;
        KeyValuePair<string, string[]>[] clients = [.. _granted.Where(client => client.Key != id)];
        return (new BootPlan
        {
            IsDevelopment = true,
            DefaultTarget = "test",
            Targets = new() { ["test"] = new PlannedTarget { Services = [id], Required = [id] } },
            Services = [service, .. clients.Select(static client => CreateClient(client.Key, client.Value))],
        }, new ServicePolicy
        {
            Rules = [.. clients.Select(static (client, i) => new ServiceRule
            {
                Id = client.Key,
                Uid = 920 + i,
                Contracts = client.Value is [ServiceRule.AllContracts] ? client.Value : [.. client.Value.Select(static permission => $"melody.settings{ServiceRule.PermissionSeparator}{permission}")],
            }), new ServiceRule { Id = id, Uid = 919, Secrets = _allowsPasswords }],
        });

        static ServiceEntry CreateClient(string id, string[] permissions)
        {
            ServiceEntry client = ManagerHarness.Service(id);
            return client with
            {
                Manifest = client.Manifest with
                {
                    Use = permissions is [ServiceRule.AllContracts] ? new ServiceRequests { AllContracts = true }
                        : new ServiceRequests { Contracts = [new ContractRequest { Contract = "melody.settings", Version = new(1, 0), Permissions = permissions }] },
                },
            };
        }
    }

    internal string Root { get; }

    internal ManagerHarness Harness { get; }

    internal ConnectionBroker Broker { get; }

    internal ChangeGate Gate { get; }

    internal SettingsManager Settings { get; }

    internal SettingsOwner Owner { get; set; } = new("image", IsTemporary: false);

    /// <summary>Gets or sets what the disk does at a step. It can throw.</summary>
    internal Action<SettingsSaveStep>? OnSave { get; set; }

    /// <summary>Gets or sets what tells that a version of System or of a package is only tried.</summary>
    internal Func<Task<string?>> FindTrial { get; set; } = static () => Task.FromResult<string?>(null);

    /// <summary>Gets the values that the processes have checked, the oldest first.</summary>
    internal List<string> Checks { get; } = [];

    /// <summary>Gets or sets what the processes answer.</summary>
    internal Func<string, string, SettingProblem[]> Check { get; set; } = static (_, _) => [];

    /// <summary>Gets the old values that the processes have converted, the oldest first.</summary>
    internal List<string> Conversions { get; } = [];

    /// <summary>Gets or sets what the processes answer to old values.</summary>
    internal Func<FakeProcess, string, Task<string>> Replace { get; set; } = static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.MethodNotFound, "There is no such method.");

    /// <summary>Opens <c>melody.settings</c> for a service.</summary>
    /// <param name="permissions">What the image grants to it.</param>
    internal ISettings Open(string client = "sample.client", params string[] permissions) =>
        Connect(new BrokerClient(client, 900, [new ContractRight("melody.settings", 1, permissions)])).GetClient<ISettings>();

    /// <summary>Opens <c>melody.settings</c> for a service that can read and change everything.</summary>
    internal ISettings OpenEditor(string client = "sample.editor") => Open(client, "read", "change");

    /// <summary>Opens <c>melody.settings</c> for a service that can only ask for a change.</summary>
    internal ISettings OpenAsker() => Open("sample.asker", "read", "propose");

    /// <summary>Lets a developer start services with diagnostics, as System does. Nothing can be deployed.</summary>
    /// <param name="folders">The folders of the deployments.</param>
    internal async Task<IDeploy> StartDeploymentsAsync(DeploymentFolders folders)
    {
        await Harness.RunAsync(manager => Broker.Provide<IDeploy>(new DeploymentManager(manager, folders.CreateStorage(), new NoDeployments(), Gate, "image", folders.Run, Harness.Time) { FindDiagnosticsProblem = Settings.FindDiagnosticsProblemAsync }));
        return Connect(_devlink, contract: "melody.deploy").GetClient<IDeploy>();
    }

    /// <summary>Tells System that a PC is not paired any more, as <c>melody.devlink</c> does.</summary>
    internal Task RemovePcAsync(RelayedPc pc) => Harness.RunAsync(_ => Broker.RemovePc(_devlink, pc.Key));

    /// <summary>Opens <c>melody.settings</c> for a paired PC, over the service that all PCs share.</summary>
    /// <param name="pc">The PC, or <see langword="null"/> when the service does not say which one it is.</param>
    internal JsonRpcConnection ConnectPc(RelayedPc? pc) => Connect(_devlink, pc);

    /// <summary>Creates a PC with a key that belongs to a letter.</summary>
    internal static RelayedPc Pc(char key, string name) => new(new string(key, 64), name);

    internal static string CreateId() => Guid.NewGuid().ToString("N");

    /// <summary>Reads the state of a group.</summary>
    internal static async Task<SettingsState> ReadAsync(ISettings client, string group = Clock)
    {
        await foreach (SettingsState state in client.WatchAsync(group).WithTimeout()) return state;
        throw new InvalidOperationException("The stream has ended.");
    }

    /// <summary>Begins a change of the first group against the values that count now.</summary>
    /// <returns>Its id.</returns>
    internal static async Task<string> BeginAsync(ISettings client, params SettingEdit[] edits) => await BeginAsync(client, (await client.ListAsync()).First().Name, edits);

    /// <summary>Begins a change of a group against the values that count now.</summary>
    /// <returns>Its id.</returns>
    internal static async Task<string> BeginAsync(ISettings client, string group, params SettingEdit[] edits)
    {
        string id = CreateId();
        SettingProblem[] problems = await client.ChangeAsync(new SettingsRequest(id, group, (await ReadAsync(client, group)).View, edits)).WaitAsync(ManagerHarness.Timeout);
        Assert.IsEmpty(problems, string.Join('|', (IEnumerable<SettingProblem>)problems));
        return id;
    }

    /// <summary>Follows a change until it does something, or until its end.</summary>
    internal static async Task<SettingsChange> UntilAsync(ISettings client, string id, string? step = null)
    {
        SettingsChange last = null!;
        await foreach (SettingsChange change in client.WatchChangeAsync(id).WithTimeout())
        {
            last = change;
            if (change.Step == step) break;
        }
        if (step is not null) Assert.AreEqual(step, last.Step, last.Error);
        return last;
    }

    /// <summary>Moves the clock as long as the change runs. Each step waits for something, and the time comes only after the answer over the connection of the client.</summary>
    internal static async Task AdvanceUntilEndAsync(SettingsMachine machine, ISettings client, string id, int seconds = 120)
    {
        Task<SettingsChange> end = UntilAsync(client, id);
        for (int i = 0; i < seconds * 4 && !end.IsCompleted; i++)
        {
            await machine.Harness.AdvanceAsync(0.25);
            await Task.Delay(1);
        }
        await end.WaitAsync(ManagerHarness.Timeout);
    }

    /// <summary>Gets the last end of a change that has no time any more, and checks that it has left nothing behind.</summary>
    internal async Task<SettingsChange> EndAsync(ISettings client, string id)
    {
        SettingsChange end = await UntilAsync(client, id);
        Assert.AreNotEqual(SettingsResult.Running, end.Result);
        Assert.IsNull(await Harness.RunAsync(_ => Gate.Busy), "The gate is open.");
        Assert.IsNull((await ReadAsync((await client.ListAsync()).First().Name)).Trial);
        return end;
    }

    /// <summary>Checks that a call is refused.</summary>
    internal static async Task<JsonRpcException> RefusedAsync(int code, Func<Task> call)
    {
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => call().WaitAsync(ManagerHarness.Timeout));
        Assert.AreEqual(code, exception.Code, exception.Message);
        return exception;
    }

    /// <summary>Gets the number and the values of the file of the first group, or <see langword="null"/> without a file.</summary>
    internal (int Revision, string Values)? ReadFile() => ReadFile(Service);

    /// <summary>Gets the number and the values of the file of a group with the name of its owner, or <see langword="null"/> without a file.</summary>
    internal (int Revision, string Values)? ReadFile(string group)
    {
        string file = Path.Combine(Root, group, "main.json");
        if (!File.Exists(file)) return null;
        StoredRevision revision = StoredRevision.Parse(File.ReadAllBytes(file), group, group);
        return (revision.Revision, revision.Values.ToJsonString());
    }

    internal string Service => Harness.Manager.Plan.Services[0].Id;

    internal JsonRpcConnection Connect(BrokerClient client, RelayedPc? pc = null, string contract = "melody.settings")
    {
        (IJsonRpcTransport own, OwnedFd end) = _sockets.CreatePair(_clients, maxAttachments: 0);
        var connection = new JsonRpcConnection(own);
        _connections.Add(connection);
        connection.Start();
        Harness.Manager.Loop.Post(_ => Broker.Open(client, contract, 1, end, pc), null);
        return connection;
    }

    internal async Task<T> RunAsync<T>(Func<SettingsManager, Task<T>> action) => await await Harness.RunAsync(_ => action(Settings)).WaitAsync(ManagerHarness.Timeout);

    /// <summary>Saves what this machine sets for a group, as an earlier start of the machine has done, or the other copy of the system.</summary>
    /// <param name="values">All of them, as JSON.</param>
    /// <param name="group">The group, or <see langword="null"/> for the first one.</param>
    internal void Store(string values, string? group = null) =>
        new SettingsStore(Root, TimeProvider.System).Save(Service, group ?? Service, "image", JsonNode.Parse(values)!.AsObject(), new SettingsAuthor("test"), []);

    /// <summary>Reads the state of a group.</summary>
    internal Task<SettingsState> ReadAsync(string group = Clock) => ReadAsync(_reader ??= Open(permissions: "read"), group);

    /// <summary>Finds what counts for a setting of the first group, with the value as a person writes it.</summary>
    internal async Task<(string Value, string Source)> FindAsync(string path)
    {
        SettingValue setting = (await ReadAsync(Service)).Values.Single(setting => setting.Path == path);
        return (SettingText.Write(JsonNode.Parse(setting.Value)!), setting.Source);
    }

    /// <summary>Changes a setting over the contract, and waits until the change has ended.</summary>
    /// <param name="path">The setting.</param>
    /// <param name="value">Its value, or <see langword="null"/> to reset it.</param>
    /// <param name="group">The group, or <see langword="null"/> for the first one.</param>
    /// <returns>What has become of the change.</returns>
    internal async Task<SettingsChange> ChangeAsync(string path, JsonNode? value, string? group = null)
    {
        _editor ??= OpenEditor();
        string id = await BeginAsync(_editor, group ?? Service, value is null ? new SettingEdit(path, SettingEditKind.Reset) : new SettingEdit(path, SettingEditKind.Set, value.ToJsonString()));
        await foreach (SettingsChange change in _editor.WatchChangeAsync(id).WithTimeout())
        {
            if (change.Step == "watching") await Harness.AdvanceAsync(3);
        }
        return await EndAsync(_editor, id);
    }

    /// <summary>Changes the first group as the service itself does, from its last process.</summary>
    /// <param name="edits">The change.</param>
    /// <param name="id">The id that a client has given to the service, or <see langword="null"/>.</param>
    /// <param name="reason">The reason.</param>
    /// <returns>What the service has to use now, or what is wrong.</returns>
    internal async Task<ServiceSettingsAnswer> ChangeOwnAsync(SettingEdit[] edits, string? id = null, string? reason = null)
    {
        FakeProcess process = Harness.Launcher.Last(Service);
        ServiceSettingsAnswer answer = await RunAsync(settings => settings.ChangeOwnAsync(new ServiceSettingsRequest(Service, edits, id, reason), Service, process));
        if (answer.Values is not null) process.TrySettings();
        return answer;
    }

    /// <summary>The last process of the service says what it has done with the values of its change.</summary>
    internal async Task UseOwnAsync(string? problem = null)
    {
        FakeProcess process = Harness.Launcher.Last(Service);
        await Harness.RunAsync(_ => Settings.UseOwn(Service, process, problem));
    }

    /// <summary>Starts the service, and gets the values of its first group.</summary>
    internal async Task<string> StartAsync()
    {
        await await Harness.RunAsync(manager => manager.StartAsync(Service, "test")).WaitAsync(ManagerHarness.Timeout);
        return Harness.Launcher.Last(Service).StartSettings![Service];
    }

    internal async Task StopAsync() => await await Harness.RunAsync(manager => manager.StopAsync(Service)).WaitAsync(ManagerHarness.Timeout);

    public async ValueTask DisposeAsync()
    {
        foreach (JsonRpcConnection connection in _connections) await connection.CloseAsync();
        await StopAsync();
        await Harness.RunAsync(_ => Broker.Dispose());
        await Harness.DisposeAsync();
        _clients.Stop();
        await _clients.Ended;
    }

    private sealed class NoDeployments : IDeploymentMachine
    {
        public Task<Stream> OpenFileAsync(string sha256, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<LogEntry[]> GetMessagesAsync(string component, TimeSpan since, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string?> FindCrashReportAsync(string component, TimeSpan since, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task StartGenerationAsync(string generation) => throw new NotSupportedException();
    }
}

internal static class SettingsStreams
{
    /// <summary>Reads a stream that has to go on. No test waits for ever.</summary>
    internal static async IAsyncEnumerable<T> WithTimeout<T>(this IAsyncEnumerable<T> items)
    {
        using var timeout = new CancellationTokenSource(ManagerHarness.Timeout);
        await foreach (T item in items.WithCancellation(timeout.Token)) yield return item;
    }
}
