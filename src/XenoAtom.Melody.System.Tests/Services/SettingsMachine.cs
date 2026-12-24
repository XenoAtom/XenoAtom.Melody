// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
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
    internal SettingsMachine(string folder, string image = "{}", bool hasDisplay = false, BootSetting[]? commandLine = null, SettingRisk risk = SettingRisk.None, string? members = null)
    {
        Root = Path.Combine(folder, "state", "settings");
        ServiceEntry service = ManagerHarness.Service(Clock);
        members ??= $"{TestSettings.Zone}, {TestSettings.Place}, {TestSettings.Cards}";
        var groups = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal) { [Clock] = TestSettings.Json(TestSettings.Schema(Clock, members, risk)) };
        if (hasDisplay) groups.Add(Display, TestSettings.Json(TestSettings.Schema(Display, TestSettings.Place)));
        Harness = new ManagerHarness(service with { Manifest = service.Manifest with { Settings = groups }, Settings = new(StringComparer.Ordinal) { [Clock] = TestSettings.Json(image) } });
        Broker = new ConnectionBroker(Harness.Manager, _sockets, Harness.Time);
        Gate = new ChangeGate(Harness.Manager.Loop);
        Settings = new SettingsManager(Harness.Manager, Gate, _ => Owner, commandLine ?? [], new SettingsStore(Root, TimeProvider.System), Root + ".json", Harness.Time);
        Harness.Manager.GetSettings = Settings.GetForStartAsync;
        Harness.Launcher.Created = process => process.OnCheckSettings = (group, values) =>
        {
            Checks.Add(values);
            return Task.FromResult(Check(group, values));
        };
        Broker.Provide<ISettings>(Settings);
    }

    internal string Root { get; }

    internal ManagerHarness Harness { get; }

    internal ConnectionBroker Broker { get; }

    internal ChangeGate Gate { get; }

    internal SettingsManager Settings { get; }

    internal SettingsOwner Owner { get; set; } = new("image", IsTemporary: false);

    /// <summary>Gets the values that the processes have checked, the oldest first.</summary>
    internal List<string> Checks { get; } = [];

    /// <summary>Gets or sets what the processes answer.</summary>
    internal Func<string, string, SettingProblem[]> Check { get; set; } = static (_, _) => [];

    /// <summary>Opens <c>melody.settings</c> for a service.</summary>
    /// <param name="permissions">What the image grants to it.</param>
    internal ISettings Open(string client = "sample.client", params string[] permissions) =>
        Connect(new BrokerClient(client, 900, [new ContractRight("melody.settings", 1, permissions)])).GetClient<ISettings>();

    internal JsonRpcConnection Connect(BrokerClient client)
    {
        (IJsonRpcTransport own, OwnedFd end) = _sockets.CreatePair(_clients, maxAttachments: 0);
        var connection = new JsonRpcConnection(own);
        _connections.Add(connection);
        connection.Start();
        Harness.Manager.Loop.Post(_ => Broker.Open(client, "melody.settings", 1, end), null);
        return connection;
    }

    internal async Task<T> RunAsync<T>(Func<SettingsManager, Task<T>> action) => await await Harness.RunAsync(_ => action(Settings)).WaitAsync(ManagerHarness.Timeout);

    internal Task<ServiceSetting[]> ListAsync(string group = Clock) => RunAsync(settings => settings.ListSettingsAsync(group));

    internal async Task<(string? Value, string Source)> FindAsync(string name)
    {
        ServiceSetting setting = (await ListAsync()).Single(setting => setting.Name == name);
        return (setting.Value, setting.Source);
    }

    internal Task<string?> ChangeAsync(string path, string? text, string group = Clock) => RunAsync(settings => settings.ChangeSettingAsync(group, path, text, new SettingsAuthor("test"), CancellationToken.None));

    /// <summary>Starts the service, and gets the values of its first group.</summary>
    internal async Task<string> StartAsync()
    {
        await await Harness.RunAsync(static manager => manager.StartAsync(Clock, "test")).WaitAsync(ManagerHarness.Timeout);
        return Harness.Launcher.Last(Clock).StartSettings![Clock];
    }

    internal async Task StopAsync() => await await Harness.RunAsync(static manager => manager.StopAsync(Clock)).WaitAsync(ManagerHarness.Timeout);

    public async ValueTask DisposeAsync()
    {
        foreach (JsonRpcConnection connection in _connections) await connection.CloseAsync();
        await StopAsync();
        await Harness.RunAsync(_ => Broker.Dispose());
        await Harness.DisposeAsync();
        _clients.Stop();
        await _clients.Ended;
    }
}
