// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The settings of the machine itself, which System has. They are changed as those of a service, but no process uses them.</summary>
[TestClass]
public sealed class MachineSettingsTests
{
    private const string Group = MachineService.Group;

    private string _folder = null!, _zones = null!;

    // The names that the kernel has got, the last one at the end.
    private readonly List<string> _names = [];
    private Func<string, bool> _refuses = static _ => false;

    [TestInitialize]
    public void CreateFolders()
    {
        _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;
        _zones = Path.Combine(_folder, "zoneinfo");
        Directory.CreateDirectory(Path.Combine(_zones, "Europe"));
        foreach (string zone in (string[])["UTC", "Europe/Paris", "Europe/Rome"]) File.WriteAllText(Path.Combine(_zones, zone), "TZif2 and more");
        File.WriteAllText(Path.Combine(_zones, "leapseconds"), "# A list, and no time zone.");
    }

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private MachineService CreateSystem(string? pairedName = "paired") => new(pairedName, _zones, name =>
    {
        if (_refuses(name)) throw new LinuxException(LinuxError.InvalidArgument, "sethostname");
        _names.Add(name);
    });

    private static Task StartAsync(SettingsMachine machine) => machine.RunAsync(static async settings =>
    {
        await settings.StartSystemAsync();
        return true;
    });

    private static SettingEdit Set(string path, string value) => new(path, SettingEditKind.Set, $"\"{value}\"");

    private void Store(string values) =>
        new SettingsStore(Path.Combine(_folder, "state", "settings"), TimeProvider.System).Save(Group, Group, ServiceRule.ImageSigner, JsonNode.Parse(values)!.AsObject(), new SettingsAuthor("test"), []);

    [TestMethod]
    [DataRow(null, null, null, "melody")]
    [DataRow(null, null, "paired", "paired")]
    [DataRow(null, "lab-1", "paired", "lab-1")]
    [DataRow("melody.set=melody.machine:name=set", "lab-1", "paired", "set")]
    [DataRow("melody.name=kernel", "lab-1", "paired", "kernel")]
    [DataRow("melody.name=kernel melody.set=melody.machine:name=set", "lab-1", "paired", "kernel")]
    [DataRow("melody.name=not_valid", "lab-1", "paired", "lab-1")]
    [DataRow(null, null, "a234567890123456789012345678901234567890123456789012345678901234", "melody")] // A pairing can have one character more than a network accepts.
    public async Task TheName_IsTheFirstOneThatIsThere(string? commandLine, string? setting, string? paired, string expected)
    {
        if (setting is not null) Store($$"""{"name":"{{setting}}"}""");
        MachineService system = CreateSystem(paired);
        await using SettingsMachine machine = new(_folder, commandLine: [.. SystemServices.GetSettings(BootConfig.Parse(commandLine ?? string.Empty))], system: system);
        await StartAsync(machine);
        Assert.AreEqual(new MachineState(expected, "UTC"), system.State);
        Assert.AreSequenceEqual([expected], _names);
    }

    [TestMethod]
    public async Task TheMachine_IsAGroupLikeTheOthers()
    {
        await using SettingsMachine machine = new(_folder, system: CreateSystem());
        await StartAsync(machine);
        ISettings client = machine.OpenEditor();
        SettingsGroup[] groups = await client.ListAsync();
        Assert.AreEqual(new SettingsGroup(Group, Group, "The name and the time zone of the machine.", "None", IsLive: false), groups[0]);
        Assert.AreEqual(Clock, groups[1].Name);
        Assert.Contains("\"timeZone\"", await client.DescribeAsync(Group));
        Assert.AreEqual(new SettingMatch(Group, "timeZone", "The time zone of the machine, such as Europe/Paris. The clock itself always runs in UTC."), (await client.SearchAsync("europe")).Single());
        SettingsState state = await ReadAsync(client, Group);
        Assert.AreSequenceEqual([new SettingValue("name", "null", "default"), new SettingValue("timeZone", "\"UTC\"", "default")], state.Values);

        // It is not a service, which somebody could start or stop.
        Assert.DoesNotContain(static service => service.Id == Group, await machine.Harness.RunAsync(static manager => manager.List()));
    }

    [TestMethod]
    public async Task AChange_IsUsedAtOnce_AndStays()
    {
        MachineService system = CreateSystem();
        await using (SettingsMachine machine = new(_folder, system: system))
        {
            await StartAsync(machine);
            ISettings client = machine.OpenEditor();
            string id = await BeginAsync(client, Group, Set("name", "Lab-1"), Set("timeZone", "Europe/Paris"));

            // No time passes: nothing has to start again, and nobody has to confirm it.
            SettingsChange end = await UntilAsync(client, id);
            Assert.AreEqual((SettingsResult.Saved, (int?)1, (string?)null), (end.Result, end.Revision, end.Notice), end.Error);
            Assert.AreEqual(new MachineState("lab-1", "Europe/Paris"), system.State);
            Assert.AreSequenceEqual(["paired", "lab-1"], _names);
            Assert.AreEqual((1, """{"name":"lab-1","timeZone":"Europe/Paris"}"""), machine.ReadFile(Group));
            Assert.AreEqual(0, machine.Harness.Launcher.Count(Clock));

            // Without the setting, the name from the pairing is there again.
            end = await UntilAsync(client, await BeginAsync(client, Group, new SettingEdit("name", SettingEditKind.Reset)));
            Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
            Assert.AreEqual("paired", _names[^1]);

            string undo = CreateId();
            Assert.IsEmpty(await client.UndoAsync(new UndoRequest(undo, Group, (await ReadAsync(client, Group)).View, 1)));
            Assert.AreEqual(SettingsResult.Saved, (await UntilAsync(client, undo)).Result);
            Assert.AreEqual("lab-1", _names[^1]);
        }

        system = CreateSystem();
        await using (SettingsMachine machine = new(_folder, system: system))
        {
            await StartAsync(machine);
            Assert.AreEqual(new MachineState("lab-1", "Europe/Paris"), system.State);
        }
    }

    [TestMethod]
    public async Task ANameThatTheKernelRefuses_IsUndone()
    {
        Store("""{"name":"old"}""");
        _refuses = static name => name == "new";
        MachineService system = CreateSystem();
        await using SettingsMachine machine = new(_folder, system: system);
        await StartAsync(machine);
        ISettings client = machine.OpenEditor();
        SettingsChange end = await UntilAsync(client, await BeginAsync(client, Group, Set("name", "new")));
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        Assert.Contains("The kernel refuses the name 'new' of the machine", end.Error!);
        Assert.AreEqual("old", system.State.Name);
        Assert.AreSequenceEqual(["old", "old"], _names);
        Assert.AreEqual((1, """{"name":"old"}"""), machine.ReadFile(Group));
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
    }

    /// <summary>Nobody sees a name that the machine does not have after its next start.</summary>
    [TestMethod]
    public async Task ADiskThatFails_BringsTheOldNameBack()
    {
        Store("""{"name":"old"}""");
        MachineService system = CreateSystem();
        await using SettingsMachine machine = new(_folder, system: system);
        await StartAsync(machine);
        ISettings client = machine.OpenEditor();
        string? seen = null;
        machine.OnSave = _ =>
        {
            seen ??= system.State.Name;
            throw new IOException("The disk is full.");
        };
        SettingsChange end = await UntilAsync(client, await BeginAsync(client, Group, Set("name", "new")));
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        Assert.Contains("The disk is full.", end.Error!);
        Assert.AreEqual("old", seen);
        Assert.AreEqual("old", system.State.Name);
        Assert.AreSequenceEqual(["old", "new", "old"], _names);
    }

    /// <summary>A service gets a copy of the kernel name and the time zone together. A failed trial must not leave the service with a name that the machine never saved.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AServiceThatStartsDuringASave_GetsOnlyTheFinalValues(bool fails)
    {
        MachineService system = CreateSystem();
        await using SettingsMachine machine = new(_folder, system: system);
        await StartAsync(machine);
        ISettings client = machine.OpenEditor();
        using var release = new ManualResetEventSlim();
        machine.OnSave = step =>
        {
            if (step != SettingsSaveStep.Write) return;
            Assert.IsTrue(release.Wait(ManagerHarness.Timeout));
            if (fails) throw new IOException("The disk is full.");
        };
        MachineState? launched = null;
        machine.Harness.Launcher.Prepare = _ => launched = new MachineState(_names[^1], system.State.TimeZone);
        string view = (await ReadAsync(client, Group)).View;
        string id = await BeginAsync(client, Group, Set("name", "trial"), Set("timeZone", "Europe/Paris"));
        await UntilAsync(client, id, "saving");
        Task started;
        try
        {
            Assert.AreEqual("trial", _names[^1]);
            Assert.AreEqual(new MachineState("paired", "UTC"), system.State);
            started = await machine.Harness.RunAsync(manager => manager.StartAsync(Clock, "test"));
            Assert.AreEqual(0, await machine.Harness.RunAsync(_ => machine.Harness.Launcher.Count(Clock)));
        }
        finally
        {
            release.Set();
        }
        Assert.AreEqual(fails ? SettingsResult.Undone : SettingsResult.Saved, (await UntilAsync(client, id)).Result);
        await started.WaitAsync(ManagerHarness.Timeout);
        Assert.AreEqual(fails ? new MachineState("paired", "UTC") : new MachineState("trial", "Europe/Paris"), launched);
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => client.ChangeAsync(new SettingsRequest(CreateId(), Group, view, [Set("name", "late")])));
    }

    [TestMethod]
    [DataRow("UTC")] // Only the source would change.
    [DataRow("Europe/Paris")] // System has already tried the setting.
    public async Task AChangedFile_IsCheckedAndApplied(string zone)
    {
        MachineService system = CreateSystem();
        await using SettingsMachine machine = new(_folder, system: system);
        await StartAsync(machine);
        ISettings client = machine.OpenEditor();
        Store("""{"name":"elsewhere","timeZone":"Europe/Gone"}""");
        string id = await BeginAsync(client, Group, Set("timeZone", zone));
        Assert.AreEqual(SettingsResult.Undone, (await UntilAsync(client, id)).Result);
        Assert.AreEqual(new MachineState("elsewhere", "UTC"), system.State);
        Assert.AreEqual("elsewhere", _names[^1]);
        Assert.AreEqual("timeZone", (await ReadAsync(client, Group)).Problems.Single().Path);
    }

    [TestMethod]
    [DataRow("Europe/Berlin")]
    [DataRow("europe/paris")] // The file system of a machine has upper and lower case, and the one of a Mac does not.
    [DataRow("Europe")]
    [DataRow("leapseconds")]
    public async Task ATimeZoneThatTheImageDoesNotHave_IsRefused(string zone)
    {
        if (zone == "europe/paris" && File.Exists(Path.Combine(_zones, zone))) Assert.Inconclusive("This file system does not tell upper and lower case apart.");
        await using SettingsMachine machine = new(_folder, system: CreateSystem());
        await StartAsync(machine);
        ISettings client = machine.OpenEditor();
        SettingProblem problem = (await client.CheckAsync(Group, [Set("timeZone", zone)])).Single();
        Assert.AreEqual("timeZone", problem.Path);
        Assert.StartsWith($"The image has no time zone '{zone}'.", problem.Text);
        Assert.AreEqual(problem, (await client.ChangeAsync(new SettingsRequest(CreateId(), Group, (await ReadAsync(client, Group)).View, [Set("timeZone", zone)]))).Single());
        Assert.IsNull(machine.ReadFile(Group));
    }

    /// <summary>Another image can have fewer time zones. The machine starts, and the rest of the settings counts.</summary>
    [TestMethod]
    public async Task ASavedTimeZoneThatIsGone_DoesNotCount()
    {
        Store("""{"name":"lab-1","timeZone":"Europe/Berlin"}""");
        MachineService system = CreateSystem();
        using var logs = new TestLog();
        await using SettingsMachine machine = new(_folder, system: system);
        await StartAsync(machine);
        Assert.AreEqual(new MachineState("lab-1", "UTC"), system.State);
        SettingsState state = await machine.ReadAsync(Group);
        Assert.AreEqual("timeZone", state.Problems.Single().Path);
        Assert.AreEqual("""{"name":"lab-1","timeZone":"Europe/Berlin"}""", state.Overrides);
        Assert.Contains(static entry => entry.Message.Contains("What this machine sets for 'timeZone' of melody.machine does not count.", StringComparison.Ordinal), logs.Entries);
    }

    [TestMethod]
    public async Task ANameOnTheKernelCommandLine_HidesAChange_UntilAStartWithoutIt()
    {
        MachineService system = CreateSystem();
        await using (SettingsMachine machine = new(_folder, commandLine: [.. SystemServices.GetSettings(BootConfig.Parse("melody.name=kernel"))], system: system))
        {
            await StartAsync(machine);
            ISettings client = machine.OpenEditor();
            SettingsChange end = await UntilAsync(client, await BeginAsync(client, Group, Set("name", "lab-1")));
            Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
            Assert.AreEqual("The kernel command line of this start sets 'name', so the change counts only after a start without it.", end.Notice);
            Assert.AreEqual("kernel", system.State.Name);
            Assert.AreSequenceEqual(["kernel"], _names);
        }

        system = CreateSystem();
        await using (SettingsMachine machine = new(_folder, system: system))
        {
            await StartAsync(machine);
            Assert.AreEqual("lab-1", system.State.Name);
        }
    }

    [TestMethod]
    public async Task TheRescueMode_IgnoresTheSettings_AndCanResetThem()
    {
        Store("""{"name":"lab-1"}""");
        MachineService system = CreateSystem();
        await using SettingsMachine machine = new(_folder, mode: SettingsMode.Rescue, system: system);
        await StartAsync(machine);
        Assert.AreEqual("paired", system.State.Name);
        ISettings client = machine.OpenEditor();
        SettingsChange end = await UntilAsync(client, await BeginAsync(client, Group, new SettingEdit("name", SettingEditKind.Reset)));
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
        Assert.AreEqual((2, "{}"), machine.ReadFile(Group));
    }

    [TestMethod]
    public async Task AProposal_IsAllowedByAnotherOne()
    {
        MachineService system = CreateSystem();
        await using SettingsMachine machine = new(_folder, system: system);
        await StartAsync(machine);
        ISettings asker = machine.OpenAsker(), editor = machine.OpenEditor();
        Assert.IsEmpty(await asker.ProposeAsync(new SettingsRequest(CreateId(), Group, (await ReadAsync(asker, Group)).View, [Set("name", "lab-1")])));
        Assert.AreEqual("paired", system.State.Name);
        SettingsQuestion question = await editor.GetProposalAsync(1);
        Assert.AreEqual("name", question.Changes.Single().Path);
        string id = CreateId();
        Assert.IsEmpty(await editor.AllowAsync(1, question.View, id));
        Assert.AreEqual(SettingsResult.Saved, (await UntilAsync(editor, id)).Result);
        Assert.AreEqual("lab-1", system.State.Name);
    }

    /// <summary>All changes of the machine wait for each other, whoever has the group.</summary>
    [TestMethod]
    public async Task WhileAServiceTriesSettings_TheMachineDoesNotChange()
    {
        await using SettingsMachine machine = new(_folder, system: CreateSystem());
        await StartAsync(machine);
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        string id = await BeginAsync(client, Clock, Set("zone", "Paris"));
        await UntilAsync(client, id, "watching");
        string view = (await ReadAsync(client, Group)).View;
        await RefusedAsync(SettingsErrorCodes.Busy, () => client.ChangeAsync(new SettingsRequest(CreateId(), Group, view, [Set("name", "lab-1")])));
        await AdvanceUntilEndAsync(machine, client, id);
        Assert.AreEqual(SettingsResult.Saved, (await UntilAsync(client, await BeginAsync(client, Group, Set("name", "lab-1")))).Result);
    }

    [TestMethod]
    public async Task EveryClient_CanFollowTheNameAndTheTimeZone()
    {
        await using SettingsMachine machine = new(_folder, system: CreateSystem());
        await StartAsync(machine);
        IMachine reader = machine.Connect(new BrokerClient("sample.reader", 901, [new ContractRight(Group, 1, [])]), contract: Group).GetClient<IMachine>();
        await using IAsyncEnumerator<MachineState> states = reader.WatchStateAsync().WithTimeout().GetAsyncEnumerator();
        Assert.IsTrue(await states.MoveNextAsync());
        Assert.AreEqual(new MachineState("paired", "UTC"), states.Current);
        ISettings client = machine.OpenEditor();
        await UntilAsync(client, await BeginAsync(client, Group, Set("timeZone", "Europe/Rome")));
        Assert.IsTrue(await states.MoveNextAsync());
        Assert.AreEqual(new MachineState("paired", "Europe/Rome"), states.Current);
    }
}
