// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Whoever uses the diagnostics of a process can read its memory. So no process with open diagnostics ever gets the text of a password.</summary>
[TestClass]
public sealed class PasswordDiagnosticsTests
{
    private const string Text = "secret-7c1e", Editor = "sample.editor", Reason = "The memory of sample.clock would have a password of this machine, and whoever uses the diagnostics of .NET can read it.";

    private string _folder = null!;
    private DeploymentFolders _deployments = null!;

    [TestInitialize]
    public void CreateFolders()
    {
        _folder = Directory.CreateTempSubdirectory("melody-diagnostics-").FullName;
        _deployments = new DeploymentFolders();
    }

    [TestCleanup]
    public void DeleteFolders()
    {
        _deployments.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [TestMethod]
    public async Task AServiceWithAPassword_DoesNotStartWithDiagnostics()
    {
        await using SettingsMachine machine = Create();
        IDeploy developer = await machine.StartDeploymentsAsync(_deployments);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await SetAsync(machine, client);
        FakeProcess process = machine.Harness.Launcher.Last(Clock);

        JsonRpcException refusal = await RefusedAsync(JsonRpcErrorCodes.WrongState, () => developer.RestartForDiagnosticsAsync(Clock));
        Assert.StartsWith(Reason, refusal.Message);
        Assert.AreSame(process, machine.Harness.Launcher.Last(Clock));
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(Clock));

        // Without the password, there is nothing to read.
        await EndSavedAsync(machine, client, await BeginAsync(client, new SettingEdit("password", SettingEditKind.Set, "null")));
        await developer.RestartForDiagnosticsAsync(Clock).WaitAsync(ManagerHarness.Timeout);
        AssertLastProcess(machine, hasDiagnostics: true, "{\"password\":null}");
    }

    /// <summary>A version from the PC always has diagnostics, and never a password. So nothing is refused.</summary>
    [TestMethod]
    public async Task ADeployedVersion_StartsWithDiagnosticsAndWithoutThePassword()
    {
        await using SettingsMachine machine = Create();
        IDeploy developer = await machine.StartDeploymentsAsync(_deployments);
        await machine.StartAsync();
        await SetAsync(machine, machine.OpenEditor());
        machine.Owner = new("image", IsTemporary: true);
        await developer.RestartForDiagnosticsAsync(Clock).WaitAsync(ManagerHarness.Timeout);
        AssertLastProcess(machine, hasDiagnostics: true, """{"password":{"$secret":false}}""");
    }

    [TestMethod]
    public async Task APasswordThatComesAfterTheRequest_IsForAnotherProcess()
    {
        await using SettingsMachine machine = Create();
        IDeploy developer = await machine.StartDeploymentsAsync(_deployments);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();

        // Nothing can be changed before the process with diagnostics is ready.
        FakeProcess first = machine.Harness.Launcher.Last(Clock);
        var stops = new TaskCompletionSource();
        await machine.Harness.RunAsync(_ => first.OnStop = (_, _) =>
        {
            stops.SetResult();
            return FakeProcess.Never();
        });
        Task restart = developer.RestartForDiagnosticsAsync(Clock);
        await stops.Task.WaitAsync(ManagerHarness.Timeout);
        Assert.Contains("sample.clock is not ready", (await RefusedAsync(JsonRpcErrorCodes.WrongState, () => TrySetAsync(client))).Message);
        await machine.Harness.RunAsync(_ => first.End(exitCode: 0));
        await restart.WaitAsync(ManagerHarness.Timeout);
        AssertLastProcess(machine, hasDiagnostics: true, "{}");

        // Now it can, and the process that gets it has none. Meanwhile, no other one can start with them.
        string id = await TrySetAsync(client);
        await UntilAsync(client, id, "watching");
        Assert.Contains(Clock, (await RefusedAsync(DeployErrorCodes.Busy, () => developer.RestartForDiagnosticsAsync(Clock))).Message);
        await EndSavedAsync(machine, client, id);
        AssertLastProcess(machine, hasDiagnostics: false, $$"""{"password":"{{Text}}"}""");
        Assert.DoesNotContain(static process => process.Development is not null && process.StartSettings![Clock].Contains(Text), machine.Harness.Launcher.Processes);
    }

    /// <summary>The refusal above comes before anything starts. This is what counts in the end, whatever the reason for the diagnostics is.</summary>
    [TestMethod]
    public async Task AProcessWithDiagnostics_NeverGetsAPassword()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();

        // The new password works only in a process that gets it.
        await SetDiagnosticsAsync(true);
        string id = await TrySetAsync(client);
        await AdvanceUntilEndAsync(machine, client, id);
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        Assert.Contains(Reason, end.Error!);
        AssertLastProcess(machine, hasDiagnostics: true, "{}");

        await SetDiagnosticsAsync(false);
        await SetAsync(machine, client);
        await machine.StopAsync();
        await SetDiagnosticsAsync(true);
        Task start = await machine.Harness.RunAsync(static manager => manager.StartAsync(Clock, "test"));
        Assert.Contains(Reason, await ManagerHarness.GetFailureAsync(start));
        Assert.IsNull(machine.Harness.Launcher.Last(Clock).StartSettings);

        // The next start is a normal one.
        await SetDiagnosticsAsync(false);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 1));
        await machine.StartAsync();
        AssertLastProcess(machine, hasDiagnostics: false, $$"""{"password":"{{Text}}"}""");
        Assert.DoesNotContain(static process => process.Development is not null && process.StartSettings is { } settings && settings[Clock].Contains(Text), machine.Harness.Launcher.Processes);

        Task SetDiagnosticsAsync(bool areOn) => machine.Harness.RunAsync(manager => manager.Development = _ => areOn ? new DevelopmentLaunch() : null);
    }

    /// <summary>The service that brings the request has the text in its memory too, such as the one with the connection of the PC.</summary>
    [TestMethod]
    public async Task AServiceWithDiagnostics_CannotBringAPassword()
    {
        await using SettingsMachine machine = Create();
        IDeploy developer = await machine.StartDeploymentsAsync(_deployments);
        ISettings client = machine.OpenEditor(Editor);
        await machine.StartAsync();
        await developer.RestartForDiagnosticsAsync(Editor).WaitAsync(ManagerHarness.Timeout);
        JsonRpcException refusal = await RefusedAsync(JsonRpcErrorCodes.WrongState, () => TrySetAsync(client));
        Assert.AreEqual("The diagnostics of sample.editor are open, so others can read its memory, and with it a password that goes through it. 'melody services restart sample.editor' closes them. Use another password then.", refusal.Message);
        Assert.IsNull(machine.ReadFile());

        // It can change everything else, and after a normal start this too.
        await EndSavedAsync(machine, client, await BeginAsync(client, new SettingEdit("place", SettingEditKind.Set, "\"Hall\"")));
        await await machine.Harness.RunAsync(static manager => manager.RestartAsync(Editor, "test")).WaitAsync(ManagerHarness.Timeout);
        await SetAsync(machine, client);
        await await machine.Harness.RunAsync(static manager => manager.StopAsync(Editor)).WaitAsync(ManagerHarness.Timeout);
    }

    private SettingsMachine Create() => new(_folder, members: $"{TestSettings.Place}, {TestSettings.Zone}, {TestSettings.Password}");

    private static void AssertLastProcess(SettingsMachine machine, bool hasDiagnostics, string settings)
    {
        FakeProcess process = machine.Harness.Launcher.Last(Clock);
        Assert.AreEqual((hasDiagnostics, settings), (process.Development is not null, process.StartSettings?[Clock]));
    }

    private static async Task<string> TrySetAsync(ISettings client)
    {
        string id = CreateId();
        Assert.IsEmpty(await client.SetPasswordsAsync(new PasswordsRequest(id, Clock, (await ReadAsync(client)).View, [], [new SettingPassword("password", Text)])).WaitAsync(ManagerHarness.Timeout));
        return id;
    }

    private static async Task SetAsync(SettingsMachine machine, ISettings client) => await EndSavedAsync(machine, client, await TrySetAsync(client));

    private static async Task EndSavedAsync(SettingsMachine machine, ISettings client, string id)
    {
        await foreach (SettingsChange change in client.WatchChangeAsync(id).WithTimeout())
        {
            if (change.Step == "watching") await machine.Harness.AdvanceAsync(3);
        }
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
    }
}
