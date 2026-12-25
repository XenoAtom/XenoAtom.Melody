// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>A service changes its own settings while it runs. The same table as for each other change counts, see <c>SettingsManager.Changing.cs</c>.</summary>
[TestClass]
public sealed class SettingsOwnChangeTests
{
    private const string Paris = """{"zone":"Paris"}""", Rome = """{"zone":"Rome"}""";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-own-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private static SettingEdit Zone(string value) => SettingEdit.Set("zone", value);

    /// <summary>Starts the service with the zone Rome, which is already saved.</summary>
    private static async Task StartAsync(SettingsMachine machine)
    {
        machine.Store(Rome);
        Assert.AreEqual(Rome, await machine.StartAsync());
    }

    /// <summary>The service has the zone Paris, and System waits until the service uses it.</summary>
    private static async Task BeginAsync(SettingsMachine machine, string? id = null)
    {
        ServiceSettingsAnswer answer = await machine.ChangeOwnAsync([Zone("Paris")], id);
        Assert.IsEmpty(answer.Problems);
        Assert.AreEqual(Paris, answer.Values);
    }

    private static Task<JsonRpcException> RefusedAsync(int code, SettingsMachine machine, string? id = null) => SettingsMachine.RefusedAsync(code, () => machine.ChangeOwnAsync([Zone("Paris")], id));

    /// <summary>The service runs in a new process with the values from before, and everything can change again.</summary>
    private static async Task AssertUndoneAsync(SettingsMachine machine, int processes = 2)
    {
        await machine.Harness.SettleAsync();
        Assert.AreEqual((1, Rome), machine.ReadFile());
        Assert.AreEqual(processes, machine.Harness.Launcher.Count(machine.Service));
        FakeProcess last = machine.Harness.Launcher.Last(machine.Service);
        Assert.AreEqual((Rome, false), (last.StartSettings![machine.Service], last.IsTrial));
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(machine.Service));
        SettingsState state = await machine.ReadAsync(machine.Service);
        Assert.AreEqual((1, Rome, "\"Rome\""), (state.Revision, state.Overrides, state.Values[0].Value));
        Assert.IsNull(state.Trial);
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
    }

    /// <summary>Nothing has changed, and the same process goes on.</summary>
    private static async Task AssertUntouchedAsync(SettingsMachine machine) => await AssertUndoneAsync(machine, processes: 1);

    [TestMethod]
    public async Task TheService_GoesOnWithItsChange()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        SettingsState before = await machine.ReadAsync();
        ServiceSettingsAnswer answer = await machine.ChangeOwnAsync([Zone("Paris")], reason: "An app wants it.");
        Assert.AreEqual(Paris, answer.Values);

        SettingsState trial = await machine.ReadAsync();
        Assert.AreNotEqual(before.View, trial.View);
        Assert.AreEqual((1, Rome, "\"Paris\""), (trial.Revision, trial.Overrides, trial.Values[0].Value));
        Assert.AreEqual(new SettingsTrial(Clock, null, "An app wants it.", 10), trial.Trial);

        // The three seconds begin when the service uses the values.
        await machine.Harness.AdvanceAsync(9.5);
        await machine.UseOwnAsync();
        Assert.AreEqual(3, (await machine.ReadAsync()).Trial!.SecondsLeft);
        FakeProcess process = machine.Harness.Launcher.Last(Clock);
        await machine.Harness.AdvanceAsync(2.999);
        Assert.AreEqual((1, Rome), machine.ReadFile());
        Assert.IsFalse(process.HasSavedSettings);
        await machine.Harness.AdvanceAsync(0.001);
        await UntilIdleAsync(machine);

        Assert.AreEqual((2, Paris), machine.ReadFile());
        Assert.IsTrue(process.HasSavedSettings);
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock), "No new start.");
        SettingsState after = await machine.ReadAsync();
        Assert.AreEqual((2, Paris, "\"Paris\""), (after.Revision, after.Overrides, after.Values[0].Value));
        Assert.IsNull(after.Trial);
        SettingsRevision revision = (await ReadHistoryAsync(machine))[0];
        Assert.AreEqual((2, Clock, null, "An app wants it."), (revision.Revision, revision.By, revision.For, revision.Reason));

        // From here on, it is like each other process.
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual((Paris, false), (machine.Harness.Launcher.Last(Clock).StartSettings![Clock], machine.Harness.Launcher.Last(Clock).IsTrial));
    }

    /// <summary>A service can make one change after the other. Each one begins with the values of the one before.</summary>
    [TestMethod]
    public async Task ASecondChange_BeginsWithTheFirst()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        await SaveAsync(machine, Zone("Paris"));
        await SaveAsync(machine, SettingEdit.Set("place", "Desk"));
        Assert.AreEqual((3, """{"zone":"Paris","place":"Desk"}"""), machine.ReadFile());

        // A client changes something, and the service then changes what it has got from there.
        Assert.AreEqual(SettingsResult.Saved, (await machine.ChangeAsync("zone", "Oslo")).Result);
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
        await SaveAsync(machine, new SettingEdit("place", SettingEditKind.Reset));
        Assert.AreEqual((5, """{"zone":"Oslo"}"""), machine.ReadFile());
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    [DataRow("The card is gone.", "sample.clock cannot use the new settings: The card is gone.")]
    [DataRow("", "sample.clock cannot use the new settings: It gives no reason.")]
    public async Task AServiceThatCannotUseThem_GetsTheOldOnes(string problem, string expected)
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        string id = CreateId();
        await BeginAsync(machine, id);
        await machine.UseOwnAsync(problem);
        SettingsChange end = await machine.EndAsync(machine.Open(), id);
        Assert.AreEqual((SettingsResult.Undone, expected), (end.Result, end.Error));
        await AssertUndoneAsync(machine);
    }

    [TestMethod]
    public async Task AServiceThatSaysNothing_GetsTheOldOnes()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        string id = CreateId();
        await BeginAsync(machine, id);
        FakeProcess process = machine.Harness.Launcher.Last(Clock);
        await machine.Harness.AdvanceAsync(9.999);
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
        await machine.Harness.AdvanceAsync(0.001);
        SettingsChange end = await machine.EndAsync(machine.Open(), id);
        Assert.AreEqual((SettingsResult.Undone, "sample.clock has not used the new settings after 10 seconds."), (end.Result, end.Error));
        await AssertUndoneAsync(machine);

        // Its answer comes too late, also for the next change.
        await UseLateAsync();
        await BeginAsync(machine);
        await UseLateAsync();
        await machine.UseOwnAsync();
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => machine.UseOwnAsync("Only the first answer counts."));
        await machine.Harness.AdvanceAsync(3);
        await UntilIdleAsync(machine);
        Assert.AreEqual((2, Paris), machine.ReadFile());

        Task UseLateAsync() => SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => machine.Harness.RunAsync(_ => machine.Settings.UseOwn(Clock, process, null)));
    }

    [TestMethod]
    public async Task OnlyTheFirstAnswerCounts_EvenBeforeTheLoopContinues()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        await BeginAsync(machine);
        FakeProcess process = machine.Harness.Launcher.Last(Clock);
        await machine.Harness.RunAsync(_ =>
        {
            machine.Settings.UseOwn(Clock, process, null);
            Assert.AreEqual(JsonRpcErrorCodes.WrongState, Assert.ThrowsExactly<JsonRpcException>(() => machine.Settings.UseOwn(Clock, process, "Too late.")).Code);
        });
        await machine.Harness.AdvanceAsync(3);
        await UntilIdleAsync(machine);
        Assert.AreEqual((2, Paris), machine.ReadFile());
    }

    /// <summary>The answer can be on the loop before a timer that is already due.</summary>
    [TestMethod]
    public async Task AnAnswerAtTheLastMoment_IsTooLate()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        await BeginAsync(machine);
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => machine.Harness.RunAsync(_ =>
        {
            machine.Harness.Time.DelayTimers(TimeSpan.FromSeconds(10));
            machine.Settings.UseOwn(Clock, machine.Harness.Launcher.Last(Clock), null);
        }));
        await machine.Harness.AdvanceAsync(1);
        await UntilIdleAsync(machine);
        await AssertUndoneAsync(machine);
    }

    [TestMethod]
    [DataRow("using")]
    [DataRow("watching")]
    [DataRow("confirming")]
    public async Task AServiceThatFails_GetsTheOldOnes(string step)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        await StartAsync(machine);
        string id = CreateId();
        await BeginAsync(machine, id);
        ISettings client = machine.Open();
        if (step != "using") await machine.UseOwnAsync();
        if (step == "confirming") await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(step, (await UntilAsync(client, id, step)).Step);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        Assert.AreEqual($"sample.clock {(step == "using" ? "has failed before it has used the new settings" : "was ready with the new settings, and then failed")}: The process was ended by the signal 11 (SIGSEGV).", end.Error);
        await AssertUndoneAsync(machine);
        ServiceStatus status = await machine.Harness.GetStatusAsync(Clock);
        Assert.AreEqual(0, status.Restarts, "It is a failure of the change.");
    }

    [TestMethod]
    public async Task AFailureWhileTheDiskWrites_StartsTheServiceWithTheNewValues()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        await BeginAsync(machine);
        machine.OnSave = step =>
        {
            if (step == SettingsSaveStep.Written) machine.Harness.Launcher.Last(Clock).End(signal: 11);
        };
        await machine.UseOwnAsync();
        await machine.Harness.AdvanceAsync(3);
        await UntilIdleAsync(machine);
        Assert.AreEqual((2, Paris), machine.ReadFile());
        Assert.AreEqual((Paris, false), (machine.Harness.Launcher.Last(Clock).StartSettings![Clock], machine.Harness.Launcher.Last(Clock).IsTrial));
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    public async Task ADiskThatFails_BringsTheOldValuesBack()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        string id = CreateId();
        await BeginAsync(machine, id);
        machine.OnSave = static step =>
        {
            if (step == SettingsSaveStep.Write) throw new IOException("The disk is full.");
        };
        await machine.UseOwnAsync();
        await machine.Harness.AdvanceAsync(3);
        SettingsChange end = await machine.EndAsync(machine.Open(), id);
        Assert.AreEqual((SettingsResult.Undone, "The new settings cannot be saved: The disk is full."), (end.Result, end.Error));
        await AssertUndoneAsync(machine);
    }

    /// <summary>The service has the values already, so it has nothing to do. The answer comes when they are on the disk.</summary>
    [TestMethod]
    public async Task TheSameValuesFromAnotherSource_AreSavedAtOnce()
    {
        await using SettingsMachine machine = new(_folder, """{ "zone": "Rome" }""");
        await machine.StartAsync();
        machine.OnSave = static step =>
        {
            if (step == SettingsSaveStep.Write) throw new IOException("The disk is full.");
        };
        JsonRpcException refusal = await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => machine.ChangeOwnAsync([Zone("Rome")]));
        Assert.AreEqual("The new settings cannot be saved: The disk is full.", refusal.Message);
        machine.OnSave = null;

        ServiceSettingsAnswer answer = await machine.ChangeOwnAsync([Zone("Rome")]);
        Assert.IsEmpty(answer.Problems);
        Assert.IsNull(answer.Values);
        Assert.AreEqual((1, Rome), machine.ReadFile());
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
        await SaveAsync(machine, Zone("Paris"));
        Assert.AreEqual((2, Paris), machine.ReadFile());
    }

    [TestMethod]
    public async Task AWrongChange_DoesNothing()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        Assert.AreEqual("zone: This must have at most 20 characters.", string.Join('|', (IEnumerable<SettingProblem>)(await machine.ChangeOwnAsync([Zone(new string('a', 21))])).Problems));
        machine.Check = static (_, values) => values.Contains("Paris") ? [new SettingProblem("zone", "This zone is not possible.")] : [];
        ServiceSettingsAnswer answer = await machine.ChangeOwnAsync([Zone("Paris")]);
        Assert.AreEqual((new SettingProblem("zone", "This zone is not possible."), null), (answer.Problems.Single(), answer.Values));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => machine.ChangeOwnAsync([]));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => machine.ChangeOwnAsync([Zone("Paris")], id: "short"));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => machine.ChangeOwnAsync([Zone("Paris")], reason: "Two\nlines"));
        await AssertUntouchedAsync(machine);
    }

    /// <summary>System knows from the connection which service calls, and which process of it.</summary>
    [TestMethod]
    public async Task AServiceChangesOnlyItsOwnGroups()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        await StartAsync(machine);
        FakeProcess process = machine.Harness.Launcher.Last(Clock);
        foreach ((string group, string service) in ((string, string)[])[(Clock, "sample.editor"), (Clock, "melody.devlink"), (Display, "sample.other"), ("sample.none", Clock), ("melody.machine", Clock)])
            await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.NotFound, () => machine.RunAsync(settings => settings.ChangeOwnAsync(new ServiceSettingsRequest(group, [Zone("Paris")]), service, process)));
        await AssertUntouchedAsync(machine);

        // It can have several groups.
        ServiceSettingsAnswer answer = await machine.RunAsync(settings => settings.ChangeOwnAsync(new ServiceSettingsRequest(Display, [SettingEdit.Set("place", "Desk")]), Clock, process));
        Assert.AreEqual("""{"place":"Desk"}""", answer.Values);
        process.TrySettings();
        await machine.UseOwnAsync();
        await machine.Harness.AdvanceAsync(3);
        await UntilIdleAsync(machine);
        Assert.AreEqual("""{"place":"Desk"}""", (await machine.ReadAsync(Display)).Overrides);
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    [TestMethod]
    public async Task OnlyTheProcessThatIsReady_ChangesSomething()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        FakeProcess first = machine.Harness.Launcher.Last(Clock);
        await machine.StopAsync();
        await StartedAsync(WhileItStarts);
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => machine.RunAsync(settings => settings.ChangeOwnAsync(new ServiceSettingsRequest(Clock, [Zone("Paris")]), Clock, first)));
        await AssertUndoneAsync(machine);

        async Task StartedAsync(Func<Task> during)
        {
            var ready = new TaskCompletionSource();
            Action<FakeProcess> created = machine.Harness.Launcher.Created!;
            machine.Harness.Launcher.Created = process =>
            {
                created(process);
                process.OnStart = () => ready.Task;
            };
            Task<string> start = machine.StartAsync();
            await machine.Harness.SettleAsync();
            await during();
            machine.Harness.Launcher.Created = created;
            await machine.Harness.RunAsync(_ => ready.SetResult());
            await start;
        }

        async Task WhileItStarts() => await RefusedAsync(JsonRpcErrorCodes.WrongState, machine);
    }

    /// <summary>The check takes its time, and the process ends meanwhile. The next one knows nothing of the change.</summary>
    [TestMethod]
    public async Task AProcessThatEndsDuringTheCheck_ChangesNothing()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        var answer = new TaskCompletionSource<SettingProblem[]>();
        FakeProcess process = machine.Harness.Launcher.Last(Clock);
        process.OnCheckSettings = (_, _) => answer.Task;
        Task<Task<ServiceSettingsAnswer>> change = machine.Harness.RunAsync(_ => machine.Settings.ChangeOwnAsync(new ServiceSettingsRequest(Clock, [Zone("Paris")]), Clock, process));
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.Harness.AdvanceAsync(1);
        answer.SetResult([]);
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, async () => await await change);
        await AssertUndoneAsync(machine);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AChangeThatNeedsAPerson_IsRefused(bool hasId)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.WeakensSecurity);
        await StartAsync(machine);
        await RefusedAsync(SettingsErrorCodes.NeedsPerson, machine, hasId ? CreateId() : null);
        await AssertUntouchedAsync(machine);
    }

    /// <summary>The app has no right for the settings. It knows the id, which it has given to the service, and nobody else does.</summary>
    [TestMethod]
    [DataRow(SettingRisk.LosesConnection, Clock, false)]
    [DataRow(SettingRisk.LosesScreen, Clock, false)]
    [DataRow(SettingRisk.None, "melody.network", false)]
    [DataRow(SettingRisk.LosesConnection, Clock, true)]
    public async Task TheClientWithTheId_FollowsAndConfirms(SettingRisk risk, string service, bool isPc)
    {
        await using SettingsMachine machine = new(_folder, risk: risk, id: service);
        await StartAsync(machine);

        // Nobody could confirm it.
        await RefusedAsync(JsonRpcErrorCodes.WrongState, machine);
        await AssertUntouchedAsync(machine);

        string id = CreateId();
        await BeginAsync(machine, id);
        ISettings app = isPc ? machine.ConnectPc(Pc('a', "desk")).GetClient<ISettings>() : machine.Open("sample.app"), itself = machine.Open(service, "read", "change");
        Assert.AreEqual(10, (await UntilAsync(app, id, "using")).SecondsLeft);
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => app.ConfirmAsync(id));
        await machine.UseOwnAsync();
        await machine.Harness.AdvanceAsync(3);
        SettingsChange change = await UntilAsync(app, id, "confirming");
        Assert.AreEqual((true, 57), (change.NeedsConfirmation, change.SecondsLeft));

        // The service cannot confirm its own change, whatever the image has granted to it. It can follow it.
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.Denied, () => itself.ConfirmAsync(id));
        Assert.AreEqual("confirming", (await UntilAsync(itself, id, "confirming")).Step);
        Assert.AreEqual((1, Rome), machine.ReadFile());
        await app.ConfirmAsync(id);
        Assert.AreEqual(new SettingsChange(SettingsResult.Saved, "saved", Revision: 2), await machine.EndAsync(app, id));
        Assert.AreEqual((2, Paris), machine.ReadFile());
        Assert.AreEqual(1, machine.Harness.Launcher.Count(service));
    }

    [TestMethod]
    public async Task WithoutTheConfirmation_TheOldValuesComeBack()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        await StartAsync(machine);
        string id = CreateId();
        await BeginAsync(machine, id);
        await machine.UseOwnAsync();
        await machine.Harness.AdvanceAsync(60);
        ISettings app = machine.Open("sample.app");
        SettingsChange end = await machine.EndAsync(app, id);
        Assert.AreEqual((SettingsResult.Undone, "Nobody has confirmed the new settings within 60 seconds."), (end.Result, end.Error));
        await SettingsMachine.RefusedAsync(SettingsErrorCodes.Undone, () => app.ConfirmAsync(id));
        await AssertUndoneAsync(machine);
    }

    /// <summary>The id opens only the changes of services, and only the one that it belongs to.</summary>
    [TestMethod]
    public async Task WithoutTheId_NobodyFollowsAChange()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        await StartAsync(machine);
        await BeginAsync(machine, CreateId());
        ISettings app = machine.Open("sample.app"), editor = machine.OpenEditor();
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.Denied, () => UntilAsync(app, CreateId()));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.Denied, () => app.ConfirmAsync(CreateId()));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.NotFound, () => editor.ConfirmAsync(CreateId()));
        await machine.UseOwnAsync("No.");
        await UntilIdleAsync(machine);

        // The change of another client stays closed, also for whoever knows the id.
        string id = await SettingsMachine.BeginAsync(editor, Zone("Oslo"));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.Denied, () => UntilAsync(app, id));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.Denied, () => app.ConfirmAsync(id));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => machine.ChangeOwnAsync([Zone("Paris")], id));
        await machine.Harness.AdvanceAsync(63);
        Assert.AreEqual(SettingsResult.Undone, (await machine.EndAsync(editor, id)).Result);
    }

    [TestMethod]
    public async Task TheSameId_IsUsedOnce()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        string id = CreateId();
        await BeginAsync(machine, id);
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, machine, id);
        ISettings editor = machine.OpenEditor();
        string view = (await ReadAsync(editor)).View;
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => editor.ChangeAsync(new SettingsRequest(id, Clock, view, [Zone("Oslo")])));
        await machine.UseOwnAsync();
        await machine.Harness.AdvanceAsync(3);
        await UntilIdleAsync(machine);
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, machine, id);
        Assert.AreEqual((2, Paris), machine.ReadFile());
    }

    [TestMethod]
    public async Task OnlyOneChange_RunsAtATime()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        ISettings editor = machine.OpenEditor();
        await BeginAsync(machine);
        await RefusedAsync(SettingsErrorCodes.Busy, machine);
        string view = (await ReadAsync(editor)).View;
        await SettingsMachine.RefusedAsync(SettingsErrorCodes.Busy, () => editor.ChangeAsync(new SettingsRequest(CreateId(), Clock, view, [Zone("Oslo")])));

        // Nobody stops the service by hand meanwhile.
        Assert.AreEqual(ServicesErrorCodes.Busy, await machine.Harness.RunAsync(_ => Assert.ThrowsExactly<JsonRpcException>(() => machine.Settings.ThrowIfReplacing(Clock)).Code));
        await machine.UseOwnAsync();
        await machine.Harness.AdvanceAsync(3);
        await UntilIdleAsync(machine);
        string id = await SettingsMachine.BeginAsync(editor, Zone("Oslo"));
        await RefusedAsync(SettingsErrorCodes.Busy, machine);
        await UntilAsync(editor, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(3, (await machine.EndAsync(editor, id)).Revision);
    }

    [TestMethod]
    public async Task RefusalsBeforeTheGate_CountToo()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        string id = CreateId();
        await BeginAsync(machine, id);
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, machine, id);
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, machine, "wrong");
        for (int i = 3; i < SettingsManager.MaxOwnChanges; i++) await RefusedAsync(SettingsErrorCodes.Busy, machine);
        await machine.UseOwnAsync();
        await machine.Harness.AdvanceAsync(3);
        await UntilIdleAsync(machine);
        await RefusedAsync(JsonRpcErrorCodes.Exhausted, machine);
        await machine.Harness.AdvanceAsync(SettingsManager.OwnChangeInterval);
        await SaveAsync(machine, Zone("Oslo"));
    }

    /// <summary>Each change writes on the disk, and stands in the way of all others.</summary>
    [TestMethod]
    public async Task TooManyChanges_AreRefused()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);

        // Also those with a mistake, and those that a new process begins.
        for (int i = 0; i < 4; i++) Assert.HasCount(1, (await machine.ChangeOwnAsync([new SettingEdit("none", SettingEditKind.Reset)])).Problems);
        await BeginAsync(machine);
        await machine.UseOwnAsync("No.");
        await UntilIdleAsync(machine);
        for (int i = 0; i < 5; i++) await SaveAsync(machine, Zone($"Zone {i}"));
        JsonRpcException refusal = await RefusedAsync(JsonRpcErrorCodes.Exhausted, machine);
        StringAssert.StartsWith(refusal.Message, "sample.clock has asked for too many changes of its settings. It can ask again in ");
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));

        // A person can always change them.
        Assert.AreEqual(SettingsResult.Saved, (await machine.ChangeAsync("zone", "Oslo")).Result);
        await RefusedAsync(JsonRpcErrorCodes.Exhausted, machine);
        await machine.Harness.AdvanceAsync(TimeSpan.FromMinutes(5));
        await SaveAsync(machine, Zone("Paris"));
        await RefusedAsync(JsonRpcErrorCodes.Exhausted, machine);
        await machine.Harness.AdvanceAsync(TimeSpan.FromMinutes(100));
        for (int i = 0; i < 10; i++) await SaveAsync(machine, Zone($"Zone {i}"));
        await RefusedAsync(JsonRpcErrorCodes.Exhausted, machine);
    }

    [TestMethod]
    public async Task AVersionFromThePc_CannotChangeItsSettings()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        machine.Owner = new SettingsOwner(ServiceRule.ImageSigner, IsTemporary: true);
        await machine.StopAsync();
        await machine.StartAsync();
        StringAssert.Contains((await RefusedAsync(JsonRpcErrorCodes.WrongState, machine)).Message, "was deployed from the PC");
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task OnlyANormalSystem_SavesAChange(bool isRescue)
    {
        await using SettingsMachine machine = new(_folder, mode: isRescue ? SettingsMode.Rescue : SettingsMode.InMemory);
        machine.Store(Rome);
        Assert.AreEqual("{}", await machine.StartAsync());
        await RefusedAsync(JsonRpcErrorCodes.WrongState, machine);
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => machine.ChangeOwnAsync([new SettingEdit("zone", SettingEditKind.Reset)]));
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    /// <summary>System has read other values from the disk, which the process does not know.</summary>
    [TestMethod]
    public async Task AProcessWithOtherValues_ChangesNothing()
    {
        await using SettingsMachine machine = new(_folder);
        await StartAsync(machine);
        ISettings editor = machine.OpenEditor();

        // Nobody knows what the disk has after this.
        string folder = Path.Combine(machine.Root, Clock), file = Path.Combine(folder, "main.json"), away = folder + ".away", fileAway = folder + ".json";
        machine.OnSave = step =>
        {
            if (step != SettingsSaveStep.Written) return;
            File.Move(file, fileAway);
            Directory.Move(folder, away);
            File.WriteAllText(folder, "");
            throw new IOException("The disk is gone.");
        };
        string id = await SettingsMachine.BeginAsync(editor, Zone("Oslo"));
        await UntilAsync(editor, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(SettingsResult.Undone, (await machine.EndAsync(editor, id)).Result);
        machine.OnSave = null;
        Assert.IsTrue(await machine.ReadAsync() is { IsUncertain: true, IsReadOnly: false });
        File.Delete(folder);
        Directory.Move(away, folder);
        File.Move(fileAway, file);

        // The disk has the new values after all, but the process has the old ones.
        Assert.AreEqual(Rome, machine.Harness.Launcher.Last(Clock).StartSettings![Clock]);
        StringAssert.Contains((await RefusedAsync(SettingsErrorCodes.OldRevision, machine)).Message, "It needs a new start");
        Assert.AreEqual((2, """{"zone":"Oslo"}"""), machine.ReadFile());
        await machine.StopAsync();
        Assert.AreEqual("""{"zone":"Oslo"}""", await machine.StartAsync());
        await SaveAsync(machine, Zone("Paris"));
        Assert.AreEqual((3, Paris), machine.ReadFile());
    }

    /// <summary>The kernel command line hides the change. For the service, nothing changes before a start without it.</summary>
    [TestMethod]
    public async Task AHiddenChange_CountsLater()
    {
        await using SettingsMachine machine = new(_folder, commandLine: new BootSetting(Clock, "zone", "Oslo"));
        machine.Store(Rome);
        await machine.StartAsync();
        ServiceSettingsAnswer answer = await machine.ChangeOwnAsync([Zone("Paris")]);
        Assert.IsEmpty(answer.Problems);
        Assert.IsNull(answer.Values);
        Assert.AreEqual((2, Paris), machine.ReadFile());
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    private static async Task SaveAsync(SettingsMachine machine, params SettingEdit[] edits)
    {
        ServiceSettingsAnswer answer = await machine.ChangeOwnAsync(edits);
        Assert.IsEmpty(answer.Problems);
        Assert.IsNotNull(answer.Values);
        await machine.UseOwnAsync();
        await machine.Harness.AdvanceAsync(3);
        await UntilIdleAsync(machine);
        Assert.IsTrue(machine.Harness.Launcher.Last(Clock).HasSavedSettings);
    }

    /// <summary>Waits for the disk, which has a thread of its own.</summary>
    private static async Task UntilIdleAsync(SettingsMachine machine)
    {
        using var timeout = new CancellationTokenSource(ManagerHarness.Timeout);
        while (await machine.Harness.RunAsync(_ => machine.Gate.Busy) is not null) await Task.Delay(1, timeout.Token);
    }

    private static async Task<List<SettingsRevision>> ReadHistoryAsync(SettingsMachine machine)
    {
        var revisions = new List<SettingsRevision>();
        await foreach (SettingsRevision revision in machine.Open(permissions: "read").GetHistoryAsync(Clock).WithTimeout()) revisions.Add(revision);
        return revisions;
    }
}
