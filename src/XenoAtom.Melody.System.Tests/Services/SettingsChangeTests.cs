// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>A change of settings, from the request to the saved values or back. The tests follow the table in <c>SettingsManager.Changing.cs</c>.</summary>
[TestClass]
public sealed class SettingsChangeTests
{
    private const string Card = "52:54:00:12:34:56";
    private const string Paris = """{"zone":"Paris"}""", Rome = """{"zone":"Rome"}""";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private static SettingEdit Zone(string value) => new("zone", SettingEditKind.Set, $"\"{value}\"");

    /// <summary>Starts the service with the zone Rome, which is already saved.</summary>
    private static async Task<ISettings> StartAsync(SettingsMachine machine)
    {
        machine.Store(Rome);
        Assert.AreEqual(Rome, await machine.StartAsync());
        Assert.AreEqual((1, Rome), machine.ReadFile());
        return machine.OpenEditor();
    }

    private static (string, bool) Describe(SettingsMachine machine) => (machine.Harness.Launcher.Last(machine.Service).StartSettings![machine.Service], machine.Harness.Launcher.Last(machine.Service).IsTrial);

    /// <summary>The machine has the values from before again, also in the file, and everything can change again.</summary>
    private static async Task<string> AssertUndoneAsync(SettingsMachine machine, ISettings client, string id, string result = SettingsResult.Undone)
    {
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual((result, (int?)null), (end.Result, end.Revision));
        Assert.AreEqual((1, Rome), machine.ReadFile());
        SettingsState state = await ReadAsync(client, machine.Service);
        Assert.AreEqual((1, Rome, "\"Rome\""), (state.Revision, state.Overrides, state.Values[0].Value));
        await RefusedAsync(SettingsErrorCodes.Undone, () => client.ConfirmAsync(id));
        return end.Error!;
    }

    private static async Task AssertRunsWithOldValuesAsync(SettingsMachine machine)
    {
        Assert.AreEqual((Rome, false), Describe(machine));
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(machine.Service));
    }

    [TestMethod]
    public async Task Change_IsSavedAfterThreeSeconds()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        SettingsState before = await ReadAsync(client);
        string id = CreateId();
        Assert.IsEmpty(await client.ChangeAsync(new SettingsRequest(id, Clock, before.View, [Zone("Paris")], "Moved")));
        SettingsChange change = await UntilAsync(client, id, "watching");
        Assert.AreEqual((SettingsResult.Running, false, 3), (change.Result, change.NeedsConfirmation, change.SecondsLeft));
        Assert.AreEqual((Paris, true), Describe(machine));
        Assert.AreEqual((1, Rome), machine.ReadFile(), "Nothing is saved before it works.");

        SettingsState trial = await ReadAsync(client);
        Assert.AreNotEqual(before.View, trial.View);
        Assert.AreEqual((1, Rome, "\"Paris\""), (trial.Revision, trial.Overrides, trial.Values[0].Value));
        Assert.AreEqual(new SettingsTrial("sample.editor", null, "Moved", 3), trial.Trial);
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => client.ConfirmAsync(id));

        await machine.Harness.AdvanceAsync(2.999);
        Assert.AreEqual(1, machine.ReadFile()!.Value.Revision);
        Assert.IsFalse(machine.Harness.Launcher.Last(Clock).HasSavedSettings);
        await machine.Harness.AdvanceAsync(0.001);
        Assert.AreEqual(new SettingsChange(SettingsResult.Saved, "saved", Revision: 2), await machine.EndAsync(client, id));
        Assert.IsTrue(machine.Harness.Launcher.Last(Clock).HasSavedSettings);
        Assert.AreEqual((2, Paris), machine.ReadFile());
        SettingsState after = await ReadAsync(client);
        Assert.AreNotEqual(trial.View, after.View);
        Assert.AreEqual((2, Paris, "\"Paris\""), (after.Revision, after.Overrides, after.Values[0].Value));
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock), "The process on trial goes on.");

        // From here on, it is like each other process.
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual((Paris, false), Describe(machine));
    }

    /// <summary>Each file is one version of the group, so its values were tried together.</summary>
    [TestMethod]
    public async Task SeveralEdits_AreOneChange()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        string id = await BeginAsync(client, Zone("Paris"), new($"cards/{Card}/address", SettingEditKind.Set, "\"10.0.0.2/8\""), new($"cards/{Card}/gateway", SettingEditKind.Set, "\"10.0.0.1\""));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(2, (await machine.EndAsync(client, id)).Revision);
        string expected = """{"zone":"Paris","cards":{"#":{"address":"10.0.0.2/8","gateway":"10.0.0.1"}}}""".Replace("#", Card);
        Assert.AreEqual((2, expected), machine.ReadFile());
        Assert.AreEqual((expected, true), Describe(machine));
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    [DataRow(SettingRisk.LosesConnection, Clock)]
    [DataRow(SettingRisk.LosesScreen, Clock)]
    [DataRow(SettingRisk.None, "melody.network")]
    [DataRow(SettingRisk.None, "melody.devlink")]
    public async Task RiskyChange_WaitsForItsClient(SettingRisk risk, string service)
    {
        await using SettingsMachine machine = new(_folder, risk: risk, id: service);
        ISettings client = await StartAsync(machine), another = machine.OpenEditor("sample.other");
        Assert.AreEqual(risk == SettingRisk.None ? "LosesConnection" : risk.ToString(), (await client.ListAsync()).Single().Risk);
        string id = await BeginAsync(client, Zone("Paris"));

        // The answer to the request passes these services.
        if (risk == SettingRisk.None) await machine.Harness.AdvanceAsync(DeploymentManager.AnswerTime);
        await UntilAsync(client, id, "watching");

        // A connection from before proves nothing.
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => client.ConfirmAsync(id));
        await machine.Harness.AdvanceAsync(3);
        SettingsChange change = await UntilAsync(client, id, "confirming");
        Assert.AreEqual((true, 57), (change.NeedsConfirmation, change.SecondsLeft));
        await machine.Harness.AdvanceAsync(56.5);
        Assert.AreEqual(1, (await UntilAsync(client, id, "confirming")).SecondsLeft);
        Assert.AreEqual((1, Rome), machine.ReadFile());

        // Another client with the same rights cannot, although it knows the id.
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => another.ConfirmAsync(id));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => UntilAsync(another, id));

        // The client has a new connection.
        ISettings again = machine.OpenEditor();
        await again.ConfirmAsync(id);
        Assert.AreEqual((SettingsResult.Saved, 2), ((await machine.EndAsync(again, id)) is var end ? end.Result : "", end.Revision));
        Assert.AreEqual((2, Paris), machine.ReadFile());
        await again.ConfirmAsync(id);
        await machine.Harness.AdvanceAsync(100);
        Assert.AreEqual((Paris, true), Describe(machine));
        Assert.AreEqual(2, machine.Harness.Launcher.Count(service));
    }

    /// <summary>The wall clock counts for nothing.</summary>
    [TestMethod]
    [DataRow(0)]
    [DataRow(-100)]
    [DataRow(100)]
    public async Task NobodyConfirms(int hours)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine);
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await UntilAsync(client, id, "confirming");
        machine.Harness.Time.ClockError = TimeSpan.FromHours(hours);
        await machine.Harness.AdvanceAsync(56.999);
        await UntilAsync(client, id, "confirming");
        await machine.Harness.AdvanceAsync(0.001);
        Assert.AreEqual("Nobody has confirmed the new settings within 60 seconds.", await AssertUndoneAsync(machine, client, id));
        await AssertRunsWithOldValuesAsync(machine);
        Assert.AreEqual(3, machine.Harness.Launcher.Count(Clock));
    }

    /// <summary>The client and the clock meet on the loop, and the first one wins. No confirmation counts after 60 seconds, also when the timer is late.</summary>
    [TestMethod]
    [DataRow(59.9999, true)]
    [DataRow(60, false)]
    [DataRow(61, false)]
    public async Task ConfirmationAtTheEnd(double seconds, bool isSaved)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine);
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await UntilAsync(client, id, "confirming");
        await machine.Harness.RunAsync(_ =>
        {
            // The timers fire while the loop is busy, and the message of the client comes first.
            var caller = new SettingsCaller("sample.editor");
            TimeSpan end = machine.Harness.Time.SinceBoot + TimeSpan.FromSeconds(seconds - 3);
            while (machine.Harness.Time.MoveToNext(end)) { }
            if (isSaved) machine.Settings.Confirm(id, caller);
            else Assert.AreEqual(SettingsErrorCodes.Undone, Assert.ThrowsExactly<JsonRpcException>(() => machine.Settings.Confirm(id, caller)).Code);
        });
        if (isSaved) Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(client, id)).Result);
        else await AssertUndoneAsync(machine, client, id);
    }

    /// <summary>Whatever the process does with the new values, the next one has the old values, and System goes on although it requires the service.</summary>
    [TestMethod]
    [DataRow("launch", "no memory")]
    [DataRow("start", "bad zone")]
    [DataRow("exit", "The process has ended with the exit code 3.")]
    [DataRow("never", "sample.clock was not ready after 10 seconds.")]
    [DataRow("refusal", "sample.clock refuses the new settings: zone: Not this one.")]
    [DataRow("broken check", "The process could not check its settings.")]
    [DataRow("endless check", "It has not checked its settings within 5 seconds.")]
    public async Task ProcessThatIsNotReady(string failure, string reason)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine);
        List<string> failed = await RequireAsync(machine);
        machine.Harness.Launcher.Prepare = process =>
        {
            // Only this process is broken. The one before has checked the same values, and has found nothing.
            machine.Harness.Launcher.Prepare = null;
            switch (failure)
            {
                case "launch": throw new IOException("no memory");
                case "start": process.OnStart = static () => FakeProcess.Fail("bad zone"); break;
                case "exit": process.OnStart = () => { process.End(exitCode: 3); return FakeProcess.Never(); }; break;
                case "never": process.OnStart = FakeProcess.Never; break;
                case "refusal": process.OnCheckSettings = static (_, _) => Task.FromResult<SettingProblem[]>([new("zone", "Not this one.")]); break;
                case "broken check": process.OnCheckSettings = static (_, _) => Task.FromException<SettingProblem[]>(new JsonRpcException(JsonRpcErrorCodes.InternalError, "Paris")); break;
                case "endless check": process.OnCheckSettings = static (_, _) => new TaskCompletionSource<SettingProblem[]>().Task; break;
            }
        };
        string id = await BeginAsync(client, Zone("Paris"));
        await AdvanceUntilEndAsync(machine, client, id);
        Assert.AreEqual(reason, await AssertUndoneAsync(machine, client, id));
        await AssertRunsWithOldValuesAsync(machine);
        Assert.IsEmpty(failed);
    }

    [TestMethod]
    [DataRow("exit", false, "The process was ended by the signal 11 (SIGSEGV).")]
    [DataRow("exit", true, "The process was ended by the signal 11 (SIGSEGV).")]
    [DataRow("hang", true, "It has not answered for 15 seconds.")]
    [DataRow("disconnect", true, "It has closed its connection to System, and its process did not end.")]
    public async Task ProcessThatWorksNotLongEnough(string failure, bool isConfirming, string reason)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine);
        List<string> failed = await RequireAsync(machine);
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        if (isConfirming)
        {
            await machine.Harness.AdvanceAsync(3);
            await UntilAsync(client, id, "confirming");
        }
        await machine.Harness.ProcessAsync(Clock, process =>
        {
            if (failure == "exit") process.End(signal: 11);
            else if (failure == "hang") process.OnPing = FakeProcess.Never;
            else process.Disconnect(null);
        });

        // The manager knows it, although nobody knows the reason yet.
        if (failure == "disconnect") await RefusedAsync(SettingsErrorCodes.Undone, () => client.ConfirmAsync(id));
        await AdvanceUntilEndAsync(machine, client, id);
        Assert.AreEqual($"sample.clock was ready with the new settings, and then failed: {reason}", await AssertUndoneAsync(machine, client, id));
        await AssertRunsWithOldValuesAsync(machine);
        Assert.IsEmpty(failed);
    }

    /// <summary>The service goes back once. When this fails too, both reasons are told, everything can change again, and the service starts as after each other failure.</summary>
    [TestMethod]
    public async Task OldValuesThatDoNotWorkEither()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        machine.Harness.Launcher.Prepare = static process => process.OnStart = static () => FakeProcess.Fail("no zones");
        string id = await BeginAsync(client, Zone("Paris"));
        await AdvanceUntilEndAsync(machine, client, id);
        Assert.AreEqual("no zones\nThe settings from before count again, but sample.clock does not work with them either: no zones", await AssertUndoneAsync(machine, client, id));
        Assert.AreEqual(3, machine.Harness.Launcher.Count(Clock));
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(10);
        await AssertRunsWithOldValuesAsync(machine);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProcessThatDoesNotDie_GetsNoSecondOne(bool isOnTrial)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine);
        if (!isOnTrial) Break(machine.Harness.Launcher.Last(Clock));
        else machine.Harness.Launcher.Prepare = Break;
        string id = await BeginAsync(client, Zone("Paris"));
        await AdvanceUntilEndAsync(machine, client, id);
        string error = await AssertUndoneAsync(machine, client, id);
        StringAssert.StartsWith(error, isOnTrial ? "Nobody has confirmed" : "sample.clock does not end, so it cannot try the new settings: Hangs in the kernel");
        StringAssert.EndsWith(error, "\nThe settings from before count again, but sample.clock does not work with them either: Hangs in the kernel");
        Assert.AreEqual(isOnTrial ? 2 : 1, machine.Harness.Launcher.Count(Clock));

        // It ends at last, and a person can start the service.
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 9));
        await machine.StartAsync();
        await AssertRunsWithOldValuesAsync(machine);

        static void Break(FakeProcess process)
        {
            process.IsKillIgnored = true;
            process.OnStop = static (_, _) => FakeProcess.Never();
        }
    }

    /// <summary>Nothing happens to the service, and the same id can be used again.</summary>
    [TestMethod]
    public async Task WrongChange_StartsNothing()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        string view = (await ReadAsync(client)).View, id = CreateId();
        machine.Check = static (_, values) => values.Contains("Atlantis", StringComparison.Ordinal) ? [new("zone", "There is no such zone.")] : [];
        Assert.AreEqual(new SettingProblem("zone", "There is no such zone."), (await client.ChangeAsync(new(id, Clock, view, [Zone("Atlantis")]))).Single());
        Assert.AreEqual("other", (await client.ChangeAsync(new(id, Clock, view, [new("other", SettingEditKind.Reset)]))).Single().Path);
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => UntilAsync(client, id));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => client.ChangeAsync(new(id, "sample.nobody", view, [Zone("Paris")])));
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => client.ChangeAsync(new(id, Clock, "0-1", [Zone("Paris")])));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.ChangeAsync(new(id, Clock, view, [])));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.ChangeAsync(new(id.ToUpperInvariant() + "0", Clock, view, [Zone("Paris")])));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.ChangeAsync(new(new string('G', 32), Clock, view, [Zone("Paris")])));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.ChangeAsync(new(id, Clock, view, [Zone("Paris")], "one\ntwo")));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.ChangeAsync(new(id, Clock, view, [Zone("Paris")], new string('x', 201))));
        machine.FindTrial = static () => Task.FromResult<string?>("The set 2 is only tried.");
        Assert.AreEqual("The set 2 is only tried.", (await RefusedAsync(JsonRpcErrorCodes.WrongState, () => client.ChangeAsync(new(id, Clock, view, [Zone("Paris")])))).Message);
        machine.FindTrial = static () => Task.FromResult<string?>(null);
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => machine.Open("sample.a", "change").ChangeAsync(new(id, Clock, view, [Zone("Paris")])));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => machine.Open("sample.b", "read").ChangeAsync(new(id, Clock, view, [Zone("Paris")])));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => machine.Open("sample.b", "read").ConfirmAsync(id));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => UntilAsync(machine.Open("sample.b", "read"), id));
        Assert.AreEqual((1, (string?)null), (machine.Harness.Launcher.Count(Clock), await machine.Harness.RunAsync(_ => machine.Gate.Busy)));
        Assert.IsEmpty(await client.ChangeAsync(new(id, Clock, view, [Zone("Paris")], new string('x', 200))));
        await UntilAsync(client, id, "watching");
    }

    /// <summary>The file of the machine has more than its values. A change that would not fit there must not be tried first.</summary>
    [TestMethod]
    public async Task ChangeThatDoesNotFitIntoTheFile_IsNotTried()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);

        // An escape in the file needs six bytes, and in a message two.
        string value = new('ä', 9000);
        SettingProblem problem = (await client.ChangeAsync(new(CreateId(), Clock, (await ReadAsync(client)).View, [new("place", SettingEditKind.Set, $"\"{value}\"")]))).Single();
        StringAssert.Contains(problem.Text, "at most 49152 are possible");
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    /// <summary>A lost answer, and a client that is not patient: there is one change, and everybody who asks for it gets the same answer.</summary>
    [TestMethod]
    public async Task SameRequestAgain_JoinsTheFirstOne()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine), again = machine.OpenEditor(), another = machine.OpenEditor("sample.other");
        var checkedValues = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => checkedValues.Task;
        var request = new SettingsRequest(CreateId(), Clock, (await ReadAsync(client)).View, [Zone("Paris")]);
        using var impatient = new CancellationTokenSource();
        Task<SettingProblem[]> first = client.ChangeAsync(request, impatient.Token);
        await UntilAsync(client, request.Id, "checking");
        Task<SettingProblem[]> second = again.ChangeAsync(request);
        impatient.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => first);
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => again.ChangeAsync(request with { Edits = [Zone("Rome")] }));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => another.ChangeAsync(request));
        await RefusedAsync(SettingsErrorCodes.Busy, () => another.ChangeAsync(request with { Id = CreateId() }));
        await machine.Harness.RunAsync(_ => checkedValues.SetResult([]));
        Assert.IsEmpty(await second);

        await UntilAsync(client, request.Id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await UntilAsync(client, request.Id, "confirming");
        Assert.IsEmpty(await again.ChangeAsync(request));
        await machine.Harness.AdvanceAsync(57);
        await AssertUndoneAsync(machine, client, request.Id);

        // Also after the end, when the view does not count any more.
        Assert.IsEmpty(await again.ChangeAsync(request));
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => again.ChangeAsync(request with { Id = CreateId() }));
        Assert.AreEqual(3, machine.Harness.Launcher.Count(Clock));
    }

    /// <summary>Whatever happens while the process checks the values, the change has not begun.</summary>
    [TestMethod]
    [DataRow("end", JsonRpcErrorCodes.WrongState)]
    [DataRow("stop", JsonRpcErrorCodes.WrongState)]
    [DataRow("time", JsonRpcErrorCodes.WrongState)]
    [DataRow("owner", SettingsErrorCodes.OldRevision)]
    [DataRow("stop all", JsonRpcErrorCodes.WrongState)]
    public async Task SomethingElseHappensDuringTheCheck(string what, int code)
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        var answer = new TaskCompletionSource<SettingProblem[]>();
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) => answer.Task;
        string id = CreateId();
        Task change = client.ChangeAsync(new(id, Clock, (await ReadAsync(client)).View, [Zone("Paris")]));
        await UntilAsync(client, id, "checking");
        await machine.Harness.SettleAsync();
        if (what == "end") await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 9));
        if (what == "stop") await machine.StopAsync();
        if (what == "time") await machine.Harness.AdvanceAsync(5);
        if (what == "owner") machine.Owner = machine.Owner with { IsTemporary = true };
        if (what == "stop all") await machine.Harness.RunAsync(static manager => manager.StopAllAsync([], keepsLog: false, CancellationToken.None));
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        await RefusedAsync(code, () => change);
        machine.Owner = machine.Owner with { IsTemporary = false };
        await machine.Harness.AdvanceAsync(1);
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        Assert.AreEqual((1, Rome), machine.ReadFile());
        Assert.AreEqual(what == "end" ? 2 : 1, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    public async Task ChangeWaitingForAPreview_DoesNotAskTheOldProcess()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        var answer = new TaskCompletionSource<SettingProblem[]>();
        int asked = 0;
        machine.Harness.Launcher.Last(Clock).OnCheckSettings = (_, _) =>
        {
            asked++;
            return answer.Task;
        };
        string view = (await ReadAsync(client)).View;
        Task preview = await machine.Harness.RunAsync(_ => machine.Settings.CheckAsync(Clock, [Zone("Oslo")]));
        Task change = await machine.Harness.RunAsync(_ => machine.Settings.ChangeAsync(new(CreateId(), Clock, view, [Zone("Paris")]), new SettingsCaller("editor"), CancellationToken.None));
        Assert.IsFalse(change.IsCompleted);
        await machine.StopAsync();
        await machine.StartAsync();
        await machine.Harness.RunAsync(_ => answer.SetResult([]));
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => preview);
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => change);
        Assert.AreEqual(1, asked);
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        await AssertRunsWithOldValuesAsync(machine);
    }

    [TestMethod]
    public async Task ACheckThatEndsLate_CannotAcceptAChange()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        machine.Check = (_, _) =>
        {
            // Time passes while the loop still handles the answer.
            machine.Harness.Time.DelayTimers(SettingsManager.CheckTimeout);
            return [];
        };
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => BeginAsync(client, Zone("Paris")));
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task ALateTimerDoesNotExtendATrialStart(bool checking)
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        machine.Harness.Launcher.Prepare = process =>
        {
            machine.Harness.Launcher.Prepare = null;
            if (checking) process.OnCheckSettings = (_, _) =>
            {
                machine.Harness.Time.DelayTimers(SettingsManager.CheckTimeout);
                return Task.FromResult<SettingProblem[]>([]);
            };
            else process.OnStart = () =>
            {
                machine.Harness.Time.DelayTimers(SettingsManager.ReadyTimeout);
                return Task.CompletedTask;
            };
        };
        string id = await BeginAsync(client, Zone("Paris"));
        await AdvanceUntilEndAsync(machine, client, id);
        Assert.Contains(checking ? "not checked" : "not ready", await AssertUndoneAsync(machine, client, id));
        await AssertRunsWithOldValuesAsync(machine);
    }

    [TestMethod]
    public async Task ARecoveryWaitingForDisk_ReleasesPendingStarts()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        var prepared = new TaskCompletionSource();
        machine.Harness.Launcher.OnPrepare = _ => prepared.Task;
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "starting");
        await machine.Harness.AdvanceAsync(SettingsManager.ReadyTimeout);
        await UntilAsync(client, id, "undoing");
        Assert.IsNull(await machine.Harness.ConnectAsync(Clock));
        Task pending = await machine.Harness.RunAsync(static manager => manager.StartAsync(Clock, "test"));
        await machine.Harness.AdvanceAsync(SettingsManager.ReadyTimeout);
        await AssertUndoneAsync(machine, client, id);
        int waiting = machine.Harness.GetWaiting(Clock);
        await machine.Harness.RunAsync(_ => prepared.SetResult());
        await AssertRunsWithOldValuesAsync(machine);
        Assert.AreEqual(0, waiting);
        Assert.Contains("not ready", await ManagerHarness.GetFailureAsync(pending));
    }

    [TestMethod]
    public async Task OnlyTheSavedValuesCountDuringRecovery()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine);
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await UntilAsync(client, id, "confirming");
        var ready = new TaskCompletionSource();
        machine.Harness.Launcher.Prepare = process => process.OnStart = () => ready.Task;
        await machine.Harness.AdvanceAsync(57);
        await UntilAsync(client, id, "undoing");
        SettingsState state = await ReadAsync(client);
        ready.SetResult();
        await AssertUndoneAsync(machine, client, id);
        Assert.AreEqual("\"Rome\"", state.Values.Single(value => value.Path == "zone").Value);
    }

    [TestMethod]
    public async Task NoSaveBeginsAfterShutdown()
    {
        await using SettingsMachine machine = new(_folder, image: Rome);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        var answer = new TaskCompletionSource<string?>();
        machine.FindTrial = () => answer.Task;
        string id = CreateId();
        Task change = client.ChangeAsync(new(id, Clock, (await ReadAsync(client)).View, [Zone("Rome")]));
        await UntilAsync(client, id, "checking");
        await await machine.Harness.RunAsync(static manager => manager.StopAllAsync([], false, CancellationToken.None));
        answer.SetResult(null);
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => change);
        Assert.IsNull(machine.ReadFile());
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
    }

    /// <summary>A change and everything else that changes the machine exclude each other, in both directions.</summary>
    [TestMethod]
    public async Task OnlyOneChangeAtATime()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine), another = machine.OpenEditor("sample.other");
        string view = (await ReadAsync(client)).View;
        ChangeGate.Pass deployment = await machine.Harness.RunAsync(_ => machine.Gate.Enter("Deployment 3 runs.", 1));
        Assert.AreEqual("Deployment 3 runs.", (await RefusedAsync(SettingsErrorCodes.Busy, () => client.ChangeAsync(new(CreateId(), Clock, view, [Zone("Paris")])))).Message);
        await machine.Harness.RunAsync(_ => deployment.Dispose());

        string id = await BeginAsync(client, Zone("Paris"));
        foreach (string step in new[] { "watching", "confirming" })
        {
            await UntilAsync(client, id, step);
            await RefusedAsync(SettingsErrorCodes.Busy, async () => await another.ChangeAsync(new(CreateId(), Clock, (await ReadAsync(another)).View, [Zone("Rome")])));
            StringAssert.StartsWith(await machine.Harness.RunAsync(_ => machine.Gate.Busy), "A change of the settings of sample.clock by sample.editor runs.");
            Assert.AreEqual(ServicesErrorCodes.Busy, await machine.Harness.RunAsync(_ => Assert.ThrowsExactly<JsonRpcException>(() => machine.Settings.ThrowIfReplacing(Clock)).Code));
            await machine.Harness.AdvanceAsync(3);
        }
        await client.ConfirmAsync(id);
        await machine.EndAsync(client, id);
        await machine.Harness.RunAsync(_ => machine.Settings.ThrowIfReplacing(Clock));
    }

    /// <summary>The disk fails at one step. What was tried does not count then, unless the file has it.</summary>
    [TestMethod]
    [DataRow("Folders", false)]
    [DataRow("Archive", false)]
    [DataRow("Write", false)]
    [DataRow("Written", true)]
    [DataRow("Prune", true)]
    public async Task FullDisk(string step, bool isSaved)
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        machine.OnSave = now =>
        {
            if (now.ToString() == step) throw new IOException("No space left on device.");
        };
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        if (isSaved)
        {
            Assert.AreEqual((SettingsResult.Saved, 2), ((await machine.EndAsync(client, id)) is var end ? end.Result : "", end.Revision));
            Assert.AreEqual((Paris, true), Describe(machine));
            Assert.AreEqual((2, Paris), machine.ReadFile());
            return;
        }
        Assert.AreEqual("The new settings cannot be saved: No space left on device.", await AssertUndoneAsync(machine, client, id));
        await AssertRunsWithOldValuesAsync(machine);

        // The next change finds the disk in order.
        machine.OnSave = null;
        id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(2, (await machine.EndAsync(client, id)).Revision);
    }

    /// <summary>The disk fails, and nobody can read the file. The old values stay in the memory. No change is possible before System knows what the disk has.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task DiskThatNobodyCanRead(bool hasNewVersion)
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        string folder = Path.Combine(machine.Root, Clock), file = Path.Combine(folder, "main.json"), away = folder + ".away", fileAway = folder + ".json";
        machine.OnSave = step =>
        {
            if (step != (hasNewVersion ? SettingsSaveStep.Written : SettingsSaveStep.Write)) return;

            // The file too: on Linux, the store has the folder open, and still reaches what is in it after the move.
            File.Move(file, fileAway);
            Directory.Move(folder, away);
            File.WriteAllText(folder, "");
            throw new IOException("I/O error.");
        };
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        StringAssert.Contains(end.Error, "It is not known which settings the disk has now");
        await AssertRunsWithOldValuesAsync(machine);
        machine.OnSave = null;
        SettingsState state = await ReadAsync(client);
        Assert.AreEqual((1, Rome), (state.Revision, state.Overrides));
        StringAssert.Contains(state.Problems.Single().Text, "it is not known which settings it has");

        // A process that starts again meanwhile gets the values that worked.
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 9));
        await machine.Harness.AdvanceAsync(1);
        await AssertRunsWithOldValuesAsync(machine);

        File.Delete(folder);
        Directory.Move(away, folder);
        File.Move(fileAway, file);
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => BeginAsync(client, Zone("Oslo")));
        state = await ReadAsync(client);
        Assert.AreEqual(hasNewVersion ? (2, Paris) : (1, Rome), (state.Revision, state.Overrides));
        Assert.IsEmpty(state.Problems);
        id = await BeginAsync(client, Zone("Oslo"));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(hasNewVersion ? 3 : 2, (await machine.EndAsync(client, id)).Revision);
    }

    [TestMethod]
    public async Task TheFirstFailedSave_KeepsTheEarlierFileInMemory()
    {
        const string service = "melody.display";
        Directory.CreateDirectory(Path.Combine(_folder, "state"));
        File.WriteAllText(Path.Combine(_folder, "state", "settings.json"), """{"format":1,"services":{"melody.display":{"way":"copy"}}}""");
        await using SettingsMachine machine = new(_folder, id: service, members: """ "useGpu": { "description":"Use a GPU.", "type":"boolean", "default":true } """);
        ISettings client = machine.OpenEditor();
        const string before = """{"useGpu":false}""";
        Assert.AreEqual(before, await machine.StartAsync());
        machine.OnSave = step =>
        {
            if (step != SettingsSaveStep.Write) return;
            Directory.Delete(Path.Combine(machine.Root, service, "earlier"), recursive: true);
            File.WriteAllText(Path.Combine(machine.Root, service, "main.json"), "{");
            throw new IOException("I/O error.");
        };
        string id = await BeginAsync(client, new SettingEdit("useGpu", SettingEditKind.Reset));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(SettingsResult.Undone, (await machine.EndAsync(client, id)).Result);
        Assert.AreEqual((before, false), Describe(machine));
        Assert.AreEqual(before, (await ReadAsync(client, service)).Overrides);
    }

    /// <summary>The disk is slow, and meanwhile the process ends, the client confirms again, or the machine stops. The disk decides which values the next process has.</summary>
    [TestMethod]
    [DataRow("exit", false)]
    [DataRow("exit", true)]
    [DataRow("nothing", false)]
    [DataRow("nothing", true)]
    public async Task SomethingElseHappensDuringTheWrite(string what, bool isFull)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine);
        using var written = new ManualResetEventSlim();
        machine.OnSave = step =>
        {
            if (step != SettingsSaveStep.Write) return;
            Assert.IsTrue(written.Wait(ManagerHarness.Timeout));
            if (isFull) throw new IOException("No space left on device.");
        };
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        await UntilAsync(client, id, "confirming");
        await client.ConfirmAsync(id);
        Assert.IsFalse((await UntilAsync(client, id, "saving")).NeedsConfirmation);
        if (what == "exit") await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 9));

        // The first confirmation counts, and the time of it is over long ago.
        await machine.Harness.AdvanceAsync(100);
        await client.ConfirmAsync(id);
        Assert.AreEqual((2, true), (machine.Harness.Launcher.Count(Clock), Describe(machine).Item2), "Nothing starts before the disk has answered.");
        written.Set();
        if (isFull)
        {
            await AssertUndoneAsync(machine, client, id);
            await AssertRunsWithOldValuesAsync(machine);
            return;
        }
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual((SettingsResult.Saved, 2), (end.Result, end.Revision));
        Assert.AreEqual(what == "exit" ? "sample.clock has ended while its settings were saved. It has started again with them." : null, end.Notice);
        Assert.AreEqual((Paris, what == "nothing"), Describe(machine));
        Assert.AreEqual((2, Paris), machine.ReadFile());
    }

    /// <summary>The end of the machine waits for no change, and only what somebody has confirmed before it is saved.</summary>
    [TestMethod]
    [DataRow("starting")]
    [DataRow("watching")]
    [DataRow("confirming")]
    [DataRow("undoing")]
    public async Task EndOfTheMachine(string step)
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection);
        ISettings client = await StartAsync(machine);
        if (step == "starting") machine.Harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        string id = await BeginAsync(client, Zone("Paris"));
        if (step is "confirming" or "undoing")
        {
            await UntilAsync(client, id, "watching");
            await machine.Harness.AdvanceAsync(3);
        }
        if (step == "undoing")
        {
            await UntilAsync(client, id, "confirming");
            machine.Harness.Launcher.Last(Clock).OnStop = static (_, _) => FakeProcess.Never();
            await machine.Harness.AdvanceAsync(57);
        }
        await UntilAsync(client, id, step);
        await machine.Harness.SettleAsync();
        machine.Harness.Launcher.Last(Clock).OnStop = static (_, _) => FakeProcess.Never();
        Task stopped = await machine.Harness.RunAsync(static manager => manager.StopAllAsync([], keepsLog: false, CancellationToken.None));
        await RefusedAsync(step == "watching" ? JsonRpcErrorCodes.WrongState : SettingsErrorCodes.Undone, () => client.ConfirmAsync(id));
        await machine.Harness.AdvanceAsync(10);
        await stopped.WaitAsync(ManagerHarness.Timeout);
        await AdvanceUntilEndAsync(machine, client, id);
        await AssertUndoneAsync(machine, client, id);
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock));
        Assert.IsTrue(machine.Harness.Launcher.Processes.All(static process => process.HasEnded));
    }

    /// <summary>The service would not notice the change, so it goes on. An entry of the machine can be equal to the one of the image, and a value to the default.</summary>
    [TestMethod]
    public async Task OnlyTheSourceChanges()
    {
        await using SettingsMachine machine = new(_folder, image: """{"place":"here"}""", risk: SettingRisk.LosesConnection);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        string view = (await ReadAsync(client)).View;
        string id = await BeginAsync(client, Zone("UTC"), new("place", SettingEditKind.Set, "\"here\""));
        Assert.AreEqual(new SettingsChange(SettingsResult.Saved, "saved", Revision: 1), await machine.EndAsync(client, id));
        Assert.AreEqual((1, """{"zone":"UTC","place":"here"}"""), machine.ReadFile());
        SettingsState state = await ReadAsync(client);
        Assert.AreNotEqual(view, state.View);
        Assert.AreEqual("UTC machine|here machine", string.Join('|', state.Values.Select(static value => $"{value.Value.Trim('"')} {value.Source}")));

        // The same again changes nothing. The answer is right only when the file still has it.
        id = await BeginAsync(client, Zone("UTC"));
        Assert.AreEqual(new SettingsChange(SettingsResult.Saved, "saved", Revision: 1), await machine.EndAsync(client, id));
        string file = Path.Combine(machine.Root, Clock, "main.json");
        byte[] content = File.ReadAllBytes(file);
        File.Delete(file);
        id = await BeginAsync(client, Zone("UTC"));
        Assert.AreEqual(SettingsResult.Undone, (await machine.EndAsync(client, id)).Result);
        state = await ReadAsync(client);
        Assert.AreEqual((1, """{"zone":"UTC","place":"here"}"""), (state.Revision, state.Overrides), "Nobody knows what has deleted the file. The service goes on with what it has.");
        StringAssert.Contains(state.Problems.Single().Text, "it is not known which settings it has");
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => BeginAsync(client, Zone("Rome")));

        // The file is back. System reads it for the next change, and whoever asks has to see this first.
        File.WriteAllBytes(file, content);
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => BeginAsync(client, Zone("Rome")));

        // A change without a process works too.
        await machine.StopAsync();
        id = await BeginAsync(client, new SettingEdit("place", SettingEditKind.Reset));
        Assert.AreEqual(new SettingsChange(SettingsResult.Saved, "saved", Revision: 2), await machine.EndAsync(client, id));
        Assert.AreEqual((2, """{"zone":"UTC"}"""), machine.ReadFile());
        Assert.IsEmpty((await ReadAsync(client)).Problems);
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    [DataRow(ServiceState.Stopped, false)]
    [DataRow(ServiceState.Backoff, true)]
    [DataRow(ServiceState.Failed, true)]
    public async Task ServiceThatDoesNotRun(ServiceState state, bool canTry)
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        if (state == ServiceState.Stopped)
        {
            await machine.StopAsync();
        }
        else
        {
            // It fails because of the zone Rome.
            machine.Harness.Launcher.Prepare = static process => process.OnStart = () => process.StartSettings![Clock] == Rome ? FakeProcess.Fail("no Rome") : Task.CompletedTask;
            await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 9));
            if (state == ServiceState.Failed) await machine.Harness.AdvanceAsync(60);
        }
        Assert.AreEqual(state, await machine.Harness.GetStateAsync(Clock));
        if (!canTry)
        {
            StringAssert.Contains((await RefusedAsync(JsonRpcErrorCodes.WrongState, () => BeginAsync(client, Zone("Paris")))).Message, "is not ready");
            Assert.AreEqual((1, Rome), machine.ReadFile());
            return;
        }
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(client, id)).Result);
        Assert.AreEqual((Paris, true), Describe(machine));
    }

    /// <summary>The kernel command line wins over the machine, so a change of the same has no effect now. The service still says whether the values can count later.</summary>
    [TestMethod]
    public async Task ChangeThatTheCommandLineHides()
    {
        await using SettingsMachine machine = new(_folder, commandLine: [new BootSetting(Clock, "zone", "Kernel")], hasDisplay: false);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        machine.Check = static (_, values) => values.Contains("Atlantis", StringComparison.Ordinal) ? [new("zone", "There is no such zone.")] : [];
        Assert.AreEqual("There is no such zone.", (await client.ChangeAsync(new(CreateId(), Clock, (await ReadAsync(client)).View, [Zone("Atlantis")]))).Single().Text);
        string id = await BeginAsync(client, Zone("Paris"));
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual((SettingsResult.Saved, 1), (end.Result, end.Revision));
        StringAssert.Contains(end.Notice, "counts only after a start without it");
        Assert.AreEqual((1, Paris), machine.ReadFile());
        Assert.AreEqual(("\"Kernel\"", "command-line"), ((await ReadAsync(client)).Values[0] is var value ? value.Value : "", value.Source));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));

        // Nobody can check it now.
        await machine.StopAsync();
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => BeginAsync(client, Zone("Oslo")));
    }

    [TestMethod]
    public async Task ATrialRefusalDoesNotRepeatAnEntry()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        machine.Harness.Launcher.Prepare = process =>
        {
            machine.Harness.Launcher.Prepare = null;
            process.OnCheckSettings = static (_, _) => Task.FromResult<SettingProblem[]>([new($"cards/{Card}/address", "Cannot use 10.0.0.2/8.")]);
        };
        string id = await BeginAsync(client, new SettingEdit($"cards/{Card}/address", SettingEditKind.Set, "\"10.0.0.2/8\""));
        await AdvanceUntilEndAsync(machine, client, id);
        string error = await AssertUndoneAsync(machine, client, id);
        Assert.Contains("cards", error);
        Assert.DoesNotContain(Card, error);
        Assert.DoesNotContain("10.0.0.2", error);
    }

    [TestMethod]
    public async Task AnEntryWithoutLeavesStillNeedsATrial()
    {
        const string members = """
            "items": { "description": "Enabled items.", "type": "object", "default": {},
              "additionalProperties": { "type": "object", "description": "An item.", "properties": {}, "additionalProperties": false } }
            """;
        await using SettingsMachine machine = new(_folder, members: members, risk: SettingRisk.LosesConnection);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        string id = await BeginAsync(client, new SettingEdit("items/key", SettingEditKind.Set, "{}"));
        await UntilAsync(client, id, "watching");
        Assert.AreEqual(("""{"items":{"key":{}}}""", true), Describe(machine));
        await machine.Harness.AdvanceAsync(60);
        Assert.AreEqual(SettingsResult.Undone, (await machine.EndAsync(client, id)).Result);
        Assert.IsNull(machine.ReadFile());
    }

    [TestMethod]
    public async Task ChangeThatTheCommandLineHides_IsRefusedWithARisk()
    {
        await using SettingsMachine machine = new(_folder, commandLine: [new BootSetting(Clock, "zone", "Kernel")], risk: SettingRisk.LosesConnection);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await RefusedAsync(SettingsErrorCodes.Hidden, () => BeginAsync(client, Zone("Paris")));
        Assert.IsNull(machine.ReadFile());
    }

    [TestMethod]
    [DataRow("melody.network")]
    [DataRow("melody.devlink")]
    public async Task AHiddenChangeOfADoor_IsNeverSafe(string service)
    {
        await using SettingsMachine machine = new(_folder, commandLine: [new BootSetting(service, $"cards/{Card}/address", "10.0.0.1/8")], id: service);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        SettingEdit edit = new($"cards/{Card}", SettingEditKind.Remove);
        await RefusedAsync(SettingsErrorCodes.Hidden, () => client.CheckAsync(service, [edit]));
        JsonRpcException refusal = await RefusedAsync(SettingsErrorCodes.Hidden, () => BeginAsync(client, edit));
        Assert.Contains("'cards'", refusal.Message);
        Assert.DoesNotContain(Card, refusal.Message);
        Assert.IsNull(machine.ReadFile());
    }

    [TestMethod]
    public async Task RescueCanResetAHiddenSetting()
    {
        await using (SettingsMachine normal = new(_folder)) await StartAsync(normal);
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.LosesConnection, commandLine: [new BootSetting(Clock, "zone", "Kernel")], mode: SettingsMode.Rescue);
        ISettings client = machine.OpenEditor();
        string id = await BeginAsync(client, new SettingEdit("zone", SettingEditKind.Reset));
        Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(client, id)).Result);
        Assert.AreEqual((2, "{}"), machine.ReadFile());
        Assert.IsEmpty(machine.Harness.Launcher.Processes);
    }

    /// <summary>One of the values can be the reason why the normal system does not start. So none counts, and each can be reset.</summary>
    [TestMethod]
    public async Task RescueMode()
    {
        await using (SettingsMachine normal = new(_folder)) await StartAsync(normal);
        await using SettingsMachine machine = new(_folder, image: """{"zone":"Image"}""", risk: SettingRisk.LosesConnection, mode: SettingsMode.Rescue);
        ISettings client = machine.OpenEditor();
        Assert.AreEqual("""{"zone":"Image"}""", await machine.StartAsync());
        SettingsState state = await ReadAsync(client);
        Assert.AreEqual((1, Rome, "\"Image\""), (state.Revision, state.Overrides, state.Values[0].Value));
        StringAssert.StartsWith(state.Notice, "This is the rescue mode");
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => BeginAsync(client, Zone("Paris")));
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => BeginAsync(client, new SettingEdit("zone", SettingEditKind.Reset), new SettingEdit($"cards/{Card}", SettingEditKind.Remove)));

        string id = await BeginAsync(client, new SettingEdit("zone", SettingEditKind.Reset));
        Assert.AreEqual(new SettingsChange(SettingsResult.Saved, "saved", Revision: 2), await machine.EndAsync(client, id));
        Assert.AreEqual((2, "{}"), machine.ReadFile());
        Assert.AreEqual("{}", (await ReadAsync(client)).Overrides);
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    public async Task SystemInMemory()
    {
        await using (SettingsMachine normal = new(_folder)) await StartAsync(normal);
        await using SettingsMachine machine = new(_folder, mode: SettingsMode.InMemory);
        ISettings client = machine.OpenEditor();
        Assert.AreEqual("{}", await machine.StartAsync());
        SettingsState state = await ReadAsync(client);
        Assert.AreEqual((0, "{}", "\"UTC\""), (state.Revision, state.Overrides, state.Values[0].Value));
        Assert.AreEqual(state.Notice, (await RefusedAsync(JsonRpcErrorCodes.WrongState, () => BeginAsync(client, Zone("Paris")))).Message);
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => BeginAsync(client, new SettingEdit("zone", SettingEditKind.Reset)));
        Assert.AreEqual((1, Rome), machine.ReadFile());
    }

    [TestMethod]
    public async Task OnlyTheLastChanges_AreRemembered()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = machine.OpenEditor();
        var ids = new List<string>();
        for (int i = 0; i <= SettingsManager.MaxFinished; i++)
        {
            ids.Add(await BeginAsync(client, new SettingEdit("zone", i % 2 == 0 ? SettingEditKind.Set : SettingEditKind.Reset, i % 2 == 0 ? "\"UTC\"" : null)));
            Assert.AreEqual(i + 1, (await UntilAsync(client, ids[i])).Revision);
        }
        await RefusedAsync(JsonRpcErrorCodes.NotFound, () => UntilAsync(client, ids[0]));
        Assert.AreEqual(2, (await UntilAsync(client, ids[1])).Revision);
    }

    /// <summary>A group belongs to its service, and the process that tries one of them gets the others as they are saved.</summary>
    [TestMethod]
    public async Task OtherGroupsOfTheService_StayAsTheyAre()
    {
        await using SettingsMachine machine = new(_folder, hasDisplay: true);
        machine.Store("""{"place":"wall"}""", Display);
        ISettings client = await StartAsync(machine);
        string view = (await ReadAsync(client, Display)).View;
        string id = await BeginAsync(client, Zone("Paris"));
        await UntilAsync(client, id, "watching");
        FakeProcess process = machine.Harness.Launcher.Last(Clock);
        Assert.AreEqual((Paris, """{"place":"wall"}"""), (process.StartSettings![Clock], process.StartSettings[Display]));
        SettingsState other = await ReadAsync(client, Display);
        Assert.AreEqual((view, null), (other.View, other.Trial));
        await machine.Harness.AdvanceAsync(3);
        await machine.EndAsync(client, id);
    }

    /// <summary>The picture stays on the screen: whatever comes of the trial, no process misses the card. What nobody needs is closed at the end.</summary>
    [TestMethod]
    public async Task KeptDescriptors_OutliveTheTrial()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = await StartAsync(machine);
        using var kept = new KeptDescriptors();
        var closed = new List<int>();
        var starts = new List<int>();
        await machine.Harness.RunAsync(manager =>
        {
            kept.Follow(manager, machine.Gate, machine.Settings.IsReplacing);
            kept.Keep(Clock, [], "card", OwnedFd.CreateForTesting(1, number => { closed.Add(number); return 0; }));
        });
        machine.Harness.Launcher.Prepare = process =>
        {
            starts.Add(kept.Get(Clock).Length);
            if (starts.Count % 2 == 1) process.OnStart = static () => FakeProcess.Fail("no picture");
        };
        string id = await BeginAsync(client, Zone("Paris"));
        await AdvanceUntilEndAsync(machine, client, id);
        Assert.AreEqual((0, "1 1"), (closed.Count, string.Join(' ', starts)));

        // Nobody starts the service again after both attempts have failed for good.
        await machine.Harness.RunAsync(static manager => manager.StopAsync(Clock));
        Assert.HasCount(1, closed);
    }

    /// <summary>Lets the target require the service, as PID 1 does with most services that have settings.</summary>
    /// <returns>What System would end for.</returns>
    private static async Task<List<string>> RequireAsync(SettingsMachine machine)
    {
        var failed = new List<string>();
        await machine.Harness.RunAsync(manager =>
        {
            manager.StartTarget("test");
            manager.Changed += () =>
            {
                if (manager.GetTargetStatus().FailedService is { } service) failed.Add(service);
            };
        });
        return failed;
    }

    /// <summary>Moves the clock as long as the change runs. Each step waits for something, and the time comes only after the answer over the connection of the client.</summary>
    private static async Task AdvanceUntilEndAsync(SettingsMachine machine, ISettings client, string id, int seconds = 120)
    {
        Task<SettingsChange> end = UntilAsync(client, id);
        for (int i = 0; i < seconds * 4 && !end.IsCompleted; i++)
        {
            await machine.Harness.AdvanceAsync(0.25);
            await Task.Delay(1);
        }
        await end.WaitAsync(ManagerHarness.Timeout);
    }
}
