// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>System gives a live group to the process that runs. The same table as for each other change counts, see <c>SettingsManager.Changing.cs</c>.</summary>
[TestClass]
public sealed class SettingsLiveTests
{
    private const string Paris = """{"zone":"Paris"}""", Rome = """{"zone":"Rome"}""";
    private const string Password = $"{TestSettings.Zone}, {TestSettings.Place}, {TestSettings.Password}";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-live-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private static SettingEdit Zone(string value) => SettingEdit.Set("zone", value);

    private static FakeProcess Last(SettingsMachine machine) => machine.Harness.Launcher.Last(machine.Service);

    /// <summary>Starts the service with the zone Rome, which is already saved.</summary>
    private async Task<SettingsMachine> StartAsync(SettingRisk risk = SettingRisk.None, string id = Clock)
    {
        var machine = new SettingsMachine(_folder, risk: risk, id: id, isLive: true);
        machine.Store(Rome);
        Assert.AreEqual(Rome, await machine.StartAsync());
        return machine;
    }

    /// <summary>Everything is as before the change, and can change again.</summary>
    /// <param name="machine">The machine.</param>
    /// <param name="processes">How many processes the service has had. With a second one, the first one could not go back.</param>
    /// <param name="live">What the first process has got while it ran.</param>
    private static async Task AssertUndoneAsync(SettingsMachine machine, int processes, params string[] live)
    {
        await machine.Harness.SettleAsync();
        CollectionAssert.AreEqual(live, machine.Harness.Launcher.Processes.First(process => process.Id == machine.Service).LiveSettings);
        Assert.AreEqual(processes, machine.Harness.Launcher.Count(machine.Service));
        FakeProcess last = Last(machine);
        if (processes == 1) Assert.IsTrue(last.HasSavedSettings, "The process knows that the values from before are saved.");
        else Assert.AreEqual((Rome, false, 0), (last.StartSettings![machine.Service], last.IsTrial, last.LiveSettings.Count));
        Assert.AreEqual((1, Rome), machine.ReadFile());
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(machine.Service));
        SettingsState state = await machine.ReadAsync(machine.Service);
        Assert.AreEqual((1, Rome, "\"Rome\"", null), (state.Revision, state.Overrides, state.Values[0].Value, state.Trial));
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        Assert.AreEqual(0, (await machine.Harness.GetStatusAsync(machine.Service)).Restarts, "It is a failure of the change.");

        // The next change begins like the first one.
        foreach (FakeProcess process in machine.Harness.Launcher.Processes) process.OnUseSettings = static (_, _) => Task.FromResult<string?>(null);
        ISettings editor = machine.OpenEditor();
        string id = await BeginAsync(editor, machine.Service, Zone("Oslo"));
        await UntilAsync(editor, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        if ((await UntilAsync(editor, id)).Result == SettingsResult.Running) Assert.Fail("The change goes on.");
        Assert.AreEqual((2, """{"zone":"Oslo"}"""), machine.ReadFile());
        Assert.AreEqual(processes, machine.Harness.Launcher.Count(machine.Service));
    }

    [TestMethod]
    public async Task TheProcess_GoesOnWithTheNewValues()
    {
        await using SettingsMachine machine = await StartAsync();
        ISettings editor = machine.OpenEditor();
        Assert.IsTrue((await editor.ListAsync()).Single().IsLive);
        var used = new TaskCompletionSource<string?>();
        FakeProcess process = Last(machine);
        process.OnUseSettings = (_, _) => used.Task;
        string view = (await ReadAsync(editor)).View, id = await BeginAsync(editor, Zone("Paris"));

        SettingsChange change = await UntilAsync(editor, id, "using");
        Assert.AreEqual(10, change.SecondsLeft);
        CollectionAssert.AreEqual(new[] { Paris }, process.LiveSettings);
        SettingsState trial = await machine.ReadAsync();
        Assert.AreNotEqual(view, trial.View);
        Assert.AreEqual((1, Rome, "\"Paris\""), (trial.Revision, trial.Overrides, trial.Values[0].Value));

        // The three seconds begin when the service uses the values.
        await machine.Harness.AdvanceAsync(9.5);
        await machine.Harness.RunAsync(_ => used.SetResult(null));
        Assert.AreEqual(3, (await UntilAsync(editor, id, "watching")).SecondsLeft);
        await machine.Harness.AdvanceAsync(2.999);
        Assert.AreEqual((1, Rome), machine.ReadFile());
        Assert.IsFalse(process.HasSavedSettings);
        await machine.Harness.AdvanceAsync(0.001);
        Assert.AreEqual(new SettingsChange(SettingsResult.Saved, "saved", Revision: 2), await machine.EndAsync(editor, id));
        Assert.AreEqual((2, Paris), machine.ReadFile());
        Assert.IsTrue(process.HasSavedSettings);
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));

        // From here on, it is like each other process.
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual((Paris, false, 0), (Last(machine).StartSettings![Clock], Last(machine).IsTrial, Last(machine).LiveSettings.Count));
    }

    [TestMethod]
    public async Task AGroupThatIsNotLive_StartsTheServiceAgain()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true, isLive: true);
        await machine.StartAsync();
        Assert.IsFalse((await machine.OpenEditor().ListAsync()).Single(static group => group.Name == Display).IsLive);
        Assert.AreEqual(SettingsResult.Saved, (await machine.ChangeAsync("place", "Desk", Display)).Result);
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
        Assert.IsEmpty(Last(machine).LiveSettings);
        Assert.AreEqual(SettingsResult.Saved, (await machine.ChangeAsync("zone", "Paris")).Result);
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
        CollectionAssert.AreEqual(new[] { Paris }, Last(machine).LiveSettings);
    }

    [TestMethod]
    [DataRow("The card is gone.", "sample.clock cannot use the new settings: The card is gone.")]
    [DataRow("", "sample.clock cannot use the new settings: It gives no reason.")]
    public async Task AProcessThatCannotUseThem_GetsTheOldOnesBack(string problem, string expected)
    {
        await using SettingsMachine machine = await StartAsync();
        Last(machine).OnUseSettings = (values, _) => Task.FromResult(values == Paris ? problem : null);
        SettingsChange end = await machine.ChangeAsync("zone", "Paris");
        Assert.AreEqual((SettingsResult.Undone, expected), (end.Result, end.Error));
        await AssertUndoneAsync(machine, 1, Paris, Rome);
    }

    [TestMethod]
    public async Task AProcessThatFailsWithAnError_GetsTheOldOnesBack()
    {
        await using SettingsMachine machine = await StartAsync();
        Last(machine).OnUseSettings = static (values, _) => values == Paris ? throw new JsonRpcException(JsonRpcErrorCodes.InternalError, "The service failed.") : Task.FromResult<string?>(null);
        SettingsChange end = await machine.ChangeAsync("zone", "Paris");
        Assert.AreEqual((SettingsResult.Undone, "sample.clock cannot use the new settings: The service failed."), (end.Result, end.Error));
        await AssertUndoneAsync(machine, 1, Paris, Rome);
    }

    /// <summary>The answer to a call that nobody waits for any more has no effect, also when the process goes on with the old values meanwhile.</summary>
    [TestMethod]
    [DataRow(null)]
    [DataRow("Too late.")]
    public async Task AProcessThatAnswersTooLate_GetsTheOldOnesBack(string? late)
    {
        await using SettingsMachine machine = await StartAsync();
        TaskCompletionSource<string?> first = new(), second = new();
        CancellationToken isOver = default;
        FakeProcess process = Last(machine);
        process.OnUseSettings = (values, cancellationToken) =>
        {
            if (values == Rome) return second.Task;
            isOver = cancellationToken;
            return first.Task;
        };
        ISettings editor = machine.OpenEditor();
        string id = await BeginAsync(editor, Zone("Paris"));
        await UntilAsync(editor, id, "using");
        await machine.Harness.AdvanceAsync(9.999);
        Assert.IsFalse(isOver.IsCancellationRequested);
        await machine.Harness.AdvanceAsync(0.001);
        await UntilAsync(editor, id, "undoing");
        Assert.IsTrue(isOver.IsCancellationRequested);

        await machine.Harness.RunAsync(_ => first.SetResult(late));
        await machine.Harness.SettleAsync();
        Assert.AreEqual("undoing", (await UntilAsync(editor, id, "undoing")).Step);
        await machine.Harness.RunAsync(_ => second.SetResult(null));
        SettingsChange end = await machine.EndAsync(editor, id);
        Assert.AreEqual((SettingsResult.Undone, "sample.clock has not used the new settings after 10 seconds."), (end.Result, end.Error));
        await AssertUndoneAsync(machine, 1, Paris, Rome);
    }

    /// <summary>The answer can be on the loop before a timer that is already due.</summary>
    [TestMethod]
    public async Task AnAnswerAtTheLastMoment_IsTooLate()
    {
        await using SettingsMachine machine = await StartAsync();
        var used = new TaskCompletionSource<string?>();
        Last(machine).OnUseSettings = (values, _) => values == Paris ? used.Task : Task.FromResult<string?>(null);
        ISettings editor = machine.OpenEditor();
        string id = await BeginAsync(editor, Zone("Paris"));
        await UntilAsync(editor, id, "using");
        await machine.Harness.RunAsync(_ =>
        {
            machine.Harness.Time.DelayTimers(TimeSpan.FromSeconds(10));
            used.SetResult(null);
        });
        await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual("sample.clock has not used the new settings after 10 seconds.", (await machine.EndAsync(editor, id)).Error);
        await AssertUndoneAsync(machine, 1, Paris, Rome);
    }

    [TestMethod]
    [DataRow("refuses", "cannot use the old settings")]
    [DataRow("hangs", "has not used the old settings after 10 seconds")]
    [DataRow("ends", "has failed before it has used the old settings")]
    public async Task AProcessThatCannotGoBack_StartsAgain(string how, string reason)
    {
        using var log = new TestLog();
        await using SettingsMachine machine = await StartAsync();
        FakeProcess process = Last(machine);
        process.OnUseSettings = (values, _) =>
        {
            if (values == Paris) return Task.FromResult<string?>("The card is gone.");
            if (how == "ends") process.End(signal: 11);
            return how == "refuses" ? Task.FromResult<string?>("The old one too.") : new TaskCompletionSource<string?>().Task;
        };
        ISettings editor = machine.OpenEditor();
        string id = await BeginAsync(editor, Zone("Paris"));
        if (how == "hangs")
        {
            await UntilAsync(editor, id, "undoing");
            await machine.Harness.AdvanceAsync(9.999);
            Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
            await machine.Harness.AdvanceAsync(0.001);
        }
        SettingsChange end = await machine.EndAsync(editor, id);
        Assert.AreEqual((SettingsResult.Undone, "sample.clock cannot use the new settings: The card is gone."), (end.Result, end.Error));
        await AssertUndoneAsync(machine, 2, Paris, Rome);
        string[] lines = [.. log.Entries.Select(static entry => entry.Message)];
        Assert.ContainsSingle(line => line == $"sample.clock {reason}, so it starts again.", lines);
        Assert.IsFalse(lines.Any(static line => line.Contains("The old one too.")), "What a service says can have a private value.");
    }

    [TestMethod]
    [DataRow("using")]
    [DataRow("watching")]
    [DataRow("confirming")]
    public async Task AProcessThatFails_StartsAgainWithTheOldOnes(string step)
    {
        await using SettingsMachine machine = await StartAsync(SettingRisk.LosesScreen);
        if (step == "using") Last(machine).OnUseSettings = static (_, _) => new TaskCompletionSource<string?>().Task;
        ISettings editor = machine.OpenEditor();
        string id = await BeginAsync(editor, Zone("Paris"));
        if (step == "confirming")
        {
            await UntilAsync(editor, id, "watching");
            await machine.Harness.AdvanceAsync(3);
        }
        await UntilAsync(editor, id, step);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        SettingsChange end = await machine.EndAsync(editor, id);
        Assert.AreEqual((SettingsResult.Undone, $"sample.clock {(step == "using" ? "has failed before it has used the new settings" : "was ready with the new settings, and then failed")}: The process was ended by the signal 11 (SIGSEGV)."), (end.Result, end.Error));
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
        CollectionAssert.AreEqual(new[] { Paris }, machine.Harness.Launcher.Processes[0].LiveSettings);
        Assert.AreEqual((Rome, false), (Last(machine).StartSettings![Clock], Last(machine).IsTrial));
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    /// <summary>The process still runs, but it does not answer to System any more. So it does not get the old values.</summary>
    [TestMethod]
    public async Task AProcessThatHangs_StartsAgainWithTheOldOnes()
    {
        await using SettingsMachine machine = await StartAsync(SettingRisk.LosesScreen);
        FakeProcess process = Last(machine);
        ISettings editor = machine.OpenEditor();
        string id = await BeginAsync(editor, Zone("Paris"));
        await UntilAsync(editor, id, "watching");
        process.OnPing = FakeProcess.Never;
        process.IsAbortIgnored = true;
        await machine.Harness.AdvanceAsync(3);
        await UntilAsync(editor, id, "confirming");
        for (int i = 0; i < 20; i++) await machine.Harness.AdvanceAsync(1);
        await UntilAsync(editor, id, "undoing");
        Assert.IsFalse(process.HasEnded);
        CollectionAssert.AreEqual(new[] { Paris }, process.LiveSettings);
        await machine.Harness.AdvanceAsync(10);
        SettingsChange end = await machine.EndAsync(editor, id);
        Assert.AreEqual((SettingsResult.Undone, "sample.clock was ready with the new settings, and then failed: It has not answered for 15 seconds."), (end.Result, end.Error));
        CollectionAssert.AreEqual(new[] { Paris }, process.LiveSettings);
        Assert.AreEqual((2, Rome, false), (machine.Harness.Launcher.Count(Clock), Last(machine).StartSettings![Clock], Last(machine).IsTrial));
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    /// <summary>The process has lost its connection, and System does not know yet how it has ended. The reason of the end counts.</summary>
    [TestMethod]
    public async Task AConnectionThatEnds_IsNoAnswer()
    {
        await using SettingsMachine machine = await StartAsync();
        FakeProcess process = Last(machine);
        process.OnUseSettings = static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The connection has ended.");
        ISettings editor = machine.OpenEditor();
        string id = await BeginAsync(editor, Zone("Paris"));
        await UntilAsync(editor, id, "using");
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 9));
        Assert.AreEqual("sample.clock has failed before it has used the new settings: The process was ended by the signal 9 (SIGKILL).", (await machine.EndAsync(editor, id)).Error);
        Assert.AreEqual((Rome, 2), (Last(machine).StartSettings![Clock], machine.Harness.Launcher.Count(Clock)));
    }

    [TestMethod]
    [DataRow(SettingRisk.LosesScreen, Clock, true)]
    [DataRow(SettingRisk.LosesScreen, Clock, false)]
    [DataRow(SettingRisk.None, "melody.network", true)]
    [DataRow(SettingRisk.None, "melody.network", false)]
    public async Task ADangerousChange_NeedsAConfirmation(SettingRisk risk, string service, bool isConfirmed)
    {
        await using SettingsMachine machine = await StartAsync(risk, service);
        ISettings editor = machine.OpenEditor();
        string id = await BeginAsync(editor, Zone("Paris"));

        // The answer to the request passes some services. The new values can cut its way.
        await machine.Harness.SettleAsync();
        Assert.HasCount(service == Clock ? 1 : 0, Last(machine).LiveSettings);
        if (service != Clock) await machine.Harness.AdvanceAsync(DeploymentManager.AnswerTime);
        await UntilAsync(editor, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(57, (await UntilAsync(editor, id, "confirming")).SecondsLeft);
        if (isConfirmed) await editor.ConfirmAsync(id);
        else await machine.Harness.AdvanceAsync(57);

        // Going back can cut a connection as well, but nobody waits for an answer then.
        if (!isConfirmed && service != Clock) await machine.Harness.AdvanceAsync(DeploymentManager.AnswerTime);
        SettingsChange end = await machine.EndAsync(editor, id);
        if (isConfirmed)
        {
            Assert.AreEqual((SettingsResult.Saved, (2, Paris)), (end.Result, machine.ReadFile()));
            Assert.AreEqual(1, machine.Harness.Launcher.Count(service));
            return;
        }
        Assert.AreEqual((SettingsResult.Undone, "Nobody has confirmed the new settings within 60 seconds."), (end.Result, end.Error));
        await SettingsMachine.RefusedAsync(SettingsErrorCodes.Undone, () => editor.ConfirmAsync(id));
        Assert.AreEqual((1, 1, Rome), (machine.Harness.Launcher.Count(service), machine.ReadFile()!.Value.Revision, Last(machine).LiveSettings[^1]));
        Assert.IsTrue(Last(machine).HasSavedSettings);
    }

    [TestMethod]
    public async Task ADiskThatFails_BringsTheOldValuesBack()
    {
        await using SettingsMachine machine = await StartAsync();
        machine.OnSave = static step =>
        {
            if (step == SettingsSaveStep.Write) throw new IOException("The disk is full.");
        };
        SettingsChange end = await machine.ChangeAsync("zone", "Paris");
        Assert.AreEqual((SettingsResult.Undone, "The new settings cannot be saved: The disk is full."), (end.Result, end.Error));
        machine.OnSave = null;
        await AssertUndoneAsync(machine, 1, Paris, Rome);
    }

    [TestMethod]
    public async Task AFailureWhileTheDiskWrites_StartsTheServiceWithTheNewValues()
    {
        await using SettingsMachine machine = await StartAsync();
        machine.OnSave = step =>
        {
            if (step == SettingsSaveStep.Written) Last(machine).End(signal: 11);
        };
        Assert.AreEqual(SettingsResult.Saved, (await machine.ChangeAsync("zone", "Paris")).Result);
        Assert.AreEqual((2, Paris), machine.ReadFile());
        Assert.AreEqual((Paris, false, 2), (Last(machine).StartSettings![Clock], Last(machine).IsTrial, machine.Harness.Launcher.Count(Clock)));
    }

    /// <summary>A process that has failed can have failed because of its settings, so only a start tells whether the new ones work.</summary>
    [TestMethod]
    public async Task AServiceThatDoesNotRun_StartsWithTheNewValues()
    {
        await using SettingsMachine machine = await StartAsync();
        machine.Harness.Launcher.Prepare = static process => process.OnStart = () => process.StartSettings![Clock] == Rome ? FakeProcess.Fail("Not in Rome.") : Task.CompletedTask;
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        Assert.AreEqual(ServiceState.Backoff, await machine.Harness.GetStateAsync(Clock));
        Assert.AreEqual(SettingsResult.Saved, (await machine.ChangeAsync("zone", "Paris")).Result);
        Assert.AreEqual((Paris, true, 0), (Last(machine).StartSettings![Clock], Last(machine).IsTrial, Last(machine).LiveSettings.Count));
    }

    /// <summary>A process gets a password only at its start. Each other change only says that the password stays.</summary>
    [TestMethod]
    public async Task AChangeOfAPassword_StartsTheServiceAgain()
    {
        await using SettingsMachine machine = new(_folder, members: Password, isLive: true);
        ISettings editor = machine.OpenEditor();
        await machine.StartAsync();
        await SetAsync("first-7c1e");
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));

        Assert.AreEqual(SettingsResult.Saved, (await machine.ChangeAsync("place", "Desk")).Result);
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
        Assert.AreEqual("""{"place":"Desk","password":{"$secret":true}}""", Last(machine).LiveSettings.Single());

        await SetAsync("second-93ab");
        Assert.AreEqual(3, machine.Harness.Launcher.Count(Clock));
        Assert.AreEqual("""{"place":"Desk","password":"second-93ab"}""", Last(machine).StartSettings![Clock]);
        Assert.AreEqual(SettingsResult.Saved, (await machine.ChangeAsync("password", null)).Result);
        Assert.AreEqual((4, """{"place":"Desk"}"""), (machine.Harness.Launcher.Count(Clock), Last(machine).StartSettings![Clock]));
        Assert.IsTrue(machine.Harness.Launcher.Processes.TrueForAll(static process => process.LiveSettings.TrueForAll(static values => !values.Contains("first") && !values.Contains("second"))));

        async Task SetAsync(string text)
        {
            string id = CreateId();
            Assert.IsEmpty(await editor.SetPasswordsAsync(new PasswordsRequest(id, Clock, (await ReadAsync(editor)).View, [], [new SettingPassword("password", text)])).WaitAsync(ManagerHarness.Timeout));
            await UntilAsync(editor, id, "watching");
            await machine.Harness.AdvanceAsync(3);
            Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(editor, id)).Result);
        }
    }

    /// <summary>The service gets its own change with the answer, and the old values back from System.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AChangeOfTheServiceItself_GoesBackWithoutAStart(bool hangs)
    {
        await using SettingsMachine machine = await StartAsync();
        var back = new TaskCompletionSource<string?>();
        FakeProcess process = Last(machine);
        process.OnUseSettings = (_, _) => back.Task;
        ServiceSettingsAnswer answer = await machine.ChangeOwnAsync([Zone("Paris")]);
        Assert.AreEqual(Paris, answer.Values);
        Assert.IsEmpty(process.LiveSettings);
        if (hangs) await machine.Harness.AdvanceAsync(10);
        else await machine.UseOwnAsync("The card is gone.");
        await machine.Harness.SettleAsync();
        CollectionAssert.AreEqual(new[] { Rome }, process.LiveSettings);

        // What it says about its own change now is no answer to the old values.
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => machine.UseOwnAsync());
        Assert.IsNotNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        await machine.Harness.RunAsync(_ => back.SetResult(null));
        await UntilIdleAsync(machine);
        await AssertUndoneAsync(machine, 1, Rome);
    }

    /// <summary>The service can remove its password, and only a new start gives it back.</summary>
    [TestMethod]
    public async Task AServiceThatHasRemovedItsPassword_StartsAgainToGetItBack()
    {
        await using SettingsMachine machine = new(_folder, members: Password, isLive: true);
        ISettings editor = machine.OpenEditor();
        await machine.StartAsync();
        string id = CreateId();
        Assert.IsEmpty(await editor.SetPasswordsAsync(new PasswordsRequest(id, Clock, (await ReadAsync(editor)).View, [], [new SettingPassword("password", "first-7c1e")])).WaitAsync(ManagerHarness.Timeout));
        await UntilAsync(editor, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await machine.EndAsync(editor, id);
        FakeProcess process = Last(machine);
        Assert.AreEqual("""{"password":null}""", (await machine.ChangeOwnAsync([new SettingEdit("password", SettingEditKind.Set, "null")])).Values);
        await machine.UseOwnAsync("No.");
        await UntilIdleAsync(machine);
        await machine.Harness.SettleAsync();
        Assert.IsEmpty(process.LiveSettings);
        Assert.AreEqual((3, """{"password":"first-7c1e"}"""), (machine.Harness.Launcher.Count(Clock), Last(machine).StartSettings![Clock]));
    }

    /// <summary>The service gets the newer setting as at its start, and never the old one.</summary>
    [TestMethod]
    public async Task ReplacedSettings_AreConverted()
    {
        const string Members = """
            "name": { "description": "The old name.", "type": "string", "default": "", "deprecated": true, "x-replaced-by": "zone" },
            """ + TestSettings.Zone + "," + TestSettings.Place;
        await using SettingsMachine machine = new(_folder, members: Members, isLive: true) { Replace = static (_, values) => Task.FromResult(values.Replace("name", "zone")) };
        machine.Store("""{"name":"Rome"}""");
        Assert.AreEqual(Rome, await machine.StartAsync());
        Assert.AreEqual(SettingsResult.Saved, (await machine.ChangeAsync("place", "Desk")).Result);
        Assert.AreEqual("""{"zone":"Rome","place":"Desk"}""", Last(machine).LiveSettings.Single());
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    /// <summary>Waits for the disk, which has a thread of its own.</summary>
    private static async Task UntilIdleAsync(SettingsMachine machine)
    {
        using var timeout = new CancellationTokenSource(ManagerHarness.Timeout);
        while (await machine.Harness.RunAsync(_ => machine.Gate.Busy) is not null) await Task.Delay(1, timeout.Token);
    }
}
