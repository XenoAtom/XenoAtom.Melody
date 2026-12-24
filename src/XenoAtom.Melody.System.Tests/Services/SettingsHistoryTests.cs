// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The earlier versions of what a machine sets, and the way back to one of them.</summary>
[TestClass]
public sealed class SettingsHistoryTests
{
    private const string Card = "52:54:00:12:34:56";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private static SettingEdit Set(string path, string value) => new(path, SettingEditKind.Set, $"\"{value}\"");

    /// <summary>Changes something, and waits until it is saved.</summary>
    private static async Task ChangeAsync(SettingsMachine machine, ISettings client, params SettingEdit[] edits)
    {
        string id = await BeginAsync(client, edits);
        await EndSavedAsync(machine, client, id);
    }

    private static async Task<SettingsChange> EndSavedAsync(SettingsMachine machine, ISettings client, string id)
    {
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
        return end;
    }

    private static async Task<SettingsRevision[]> GetHistoryAsync(ISettings client)
    {
        var versions = new List<SettingsRevision>();
        await foreach (SettingsRevision version in client.GetHistoryAsync(Clock).WithTimeout()) versions.Add(version);
        return [.. versions];
    }

    private static string Describe(IEnumerable<SettingsRevision> versions) => string.Join(' ', versions.Select(static version => $"{version.Revision}:{string.Join(',', version.Changed)}"));

    private static async Task<SettingProblem[]> UndoAsync(ISettings client, string id, int earlier, string? reason = null) =>
        await client.UndoAsync(new UndoRequest(id, Clock, (await ReadAsync(client)).View, earlier, reason)).WaitAsync(ManagerHarness.Timeout);

    /// <summary>Writes a file as the other copy of the system does.</summary>
    private static void WriteVersion(SettingsMachine machine, string file, int revision, string values)
    {
        string path = Path.Combine(machine.Root, Clock, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var version = new StoredRevision { Revision = revision, Time = DateTimeOffset.UnixEpoch, By = "test", Service = Clock, Group = Clock, Owner = "image", Values = JsonNode.Parse(values)!.AsObject() };
        File.WriteAllBytes(path, version.ToJson());
    }

    [TestMethod]
    public async Task History_TellsWhoHasChangedWhat()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        Assert.IsEmpty(await GetHistoryAsync(client));

        string id = CreateId();
        Assert.IsEmpty(await client.ChangeAsync(new SettingsRequest(id, Clock, (await ReadAsync(client)).View, [Set("zone", "Rome"), Set($"cards/{Card}/address", "10.0.0.2/8")], "The clock moves")));
        await EndSavedAsync(machine, client, id);
        await ChangeAsync(machine, machine.OpenEditor("sample.other"), new SettingEdit($"cards/{Card}", SettingEditKind.Remove));

        SettingsRevision[] versions = await GetHistoryAsync(client);
        Assert.AreEqual($"2:cards/{Card} 1:zone,cards/{Card} 0:", Describe(versions));
        Assert.AreEqual(("sample.other", null, "sample.editor", "The clock moves", "melody.system"), (versions[0].By, versions[0].Reason, versions[1].By, versions[1].Reason, versions[2].By));
        Assert.IsTrue(versions[0].Time > versions[1].Time);

        // Its keys can be private.
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => GetHistoryAsync(machine.Open(permissions: "change")));
        await RefusedAsync(JsonRpcErrorCodes.NotFound, async () =>
        {
            await foreach (SettingsRevision _ in client.GetHistoryAsync("sample.none").WithTimeout())
            {
            }
        });
    }

    [TestMethod]
    public async Task OldestVersion_DoesNotGuessWhatHasChanged()
    {
        await using SettingsMachine machine = new(_folder);
        WriteVersion(machine, "main.json", 7, """{"zone":"g"}""");
        WriteVersion(machine, "earlier/main.7.json", 7, """{"zone":"g"}""");
        WriteVersion(machine, "earlier/main.6.json", 6, """{"zone":"f","place":"x"}""");
        WriteVersion(machine, "earlier/main.4.json", 4, """{"zone":"d","place":"x"}""");
        File.WriteAllText(Path.Combine(machine.Root, Clock, "earlier", "main.5.json"), "{");
        File.WriteAllText(Path.Combine(machine.Root, Clock, "earlier", "main.3.bad"), "{");
        Assert.AreEqual("7:zone,place 6:zone 4:", Describe(await GetHistoryAsync(machine.OpenEditor())));
    }

    [TestMethod]
    public async Task ManyDifferences_AreOnlyNames()
    {
        await using SettingsMachine machine = new(_folder);
        string cards = string.Join(',', Enumerable.Range(0, SettingsManager.MaxEdits).Select(static i => $$"""
            "52:54:00:12:34:{{i:x2}}":{"address":"10.0.0.2/8"}
            """));
        WriteVersion(machine, "main.json", 2, $$$"""{"zone":"b","cards":{{{{cards}}}}}""");
        WriteVersion(machine, "earlier/main.1.json", 1, """{"zone":"a"}""");
        Assert.AreEqual("2:zone,cards 1:", Describe(await GetHistoryAsync(machine.OpenEditor())));
    }

    [TestMethod]
    public async Task Undo_IsANewChange()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await ChangeAsync(machine, client, Set("zone", "Rome"), Set("place", "here"));
        await ChangeAsync(machine, client, Set("zone", "Paris"), new SettingEdit("place", SettingEditKind.Reset));

        string id = CreateId();
        Assert.IsEmpty(await UndoAsync(client, id, earlier: 1, "It was right"));
        Assert.AreEqual((3, """{"zone":"Rome","place":"here"}"""), ((await EndSavedAsync(machine, client, id)).Revision!.Value, machine.ReadFile()!.Value.Values));
        Assert.AreEqual("""{"zone":"Rome","place":"here"}""", machine.Harness.Launcher.Last(Clock).StartSettings![Clock]);
        SettingsRevision[] versions = await GetHistoryAsync(client);
        Assert.AreEqual("3:zone,place 2:zone,place 1:zone,place 0:", Describe(versions));
        Assert.AreEqual("It was right", versions[0].Reason);

        // Also to the time before the first change.
        id = CreateId();
        Assert.IsEmpty(await UndoAsync(client, id, earlier: 0));
        Assert.AreEqual(4, (await EndSavedAsync(machine, client, id)).Revision);
        Assert.AreEqual((4, "{}"), machine.ReadFile());

        // A retry joins the first request, and another version with the same id is another request.
        var request = new UndoRequest(CreateId(), Clock, (await ReadAsync(client)).View, 1);
        Assert.IsEmpty(await client.UndoAsync(request));
        Assert.IsEmpty(await client.UndoAsync(request));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.UndoAsync(request with { Earlier = 2 }));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.ChangeAsync(new SettingsRequest(request.Id, Clock, request.View, [Set("zone", "Rome")])));
        Assert.AreEqual(5, (await EndSavedAsync(machine, client, request.Id)).Revision);
    }

    /// <summary>The values from before can be wrong today: the image, the program and the kernel command line can have changed since then.</summary>
    [TestMethod]
    public async Task Undo_IsCheckedAgainstToday()
    {
        await using SettingsMachine machine = new(_folder, commandLine: [new BootSetting(Clock, "place", "there")], hasDisplay: false, risk: SettingRisk.LosesConnection);
        WriteVersion(machine, "main.json", 5, """{"zone":"now"}""");
        WriteVersion(machine, "earlier/main.4.json", 4, $$"""{"zone":"{{new string('x', 21)}}"}""");
        WriteVersion(machine, "earlier/main.3.json", 3, """{"zone":"refused"}""");
        WriteVersion(machine, "earlier/main.2.json", 2, """{"zone":"now","place":"here"}""");
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        machine.Check = static (_, values) => values.Contains("refused") ? [new SettingProblem("zone", "Not this one.")] : [];

        Assert.AreEqual("zone: This must have at most 20 characters.", (await UndoAsync(client, CreateId(), earlier: 4)).Single().ToString());
        Assert.AreEqual("zone: Not this one.", (await UndoAsync(client, CreateId(), earlier: 3)).Single().ToString());
        await RefusedAsync(SettingsErrorCodes.Hidden, () => UndoAsync(client, CreateId(), earlier: 2));
        foreach (int earlier in (int[])[-1, 0, 1, 6]) await RefusedAsync(JsonRpcErrorCodes.NotFound, () => UndoAsync(client, CreateId(), earlier));
        await RefusedAsync(SettingsErrorCodes.OldRevision, () => client.UndoAsync(new UndoRequest(CreateId(), Clock, "old", 3)));
        await RefusedAsync(JsonRpcErrorCodes.Denied, () => UndoAsync(machine.Open(permissions: "read"), CreateId(), earlier: 3));
        Assert.AreEqual((5, """{"zone":"now"}"""), machine.ReadFile());
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        Assert.AreEqual(1, machine.Harness.Launcher.Count(Clock));
    }

    [TestMethod]
    public async Task UndoCannotReplaceAnInvalidValueWithAnotherInvalidValue()
    {
        await using SettingsMachine machine = new(_folder);
        WriteVersion(machine, "main.json", 2, $$"""{"zone":"{{new string('x', 21)}}"}""");
        WriteVersion(machine, "earlier/main.1.json", 1, $$"""{"zone":"{{new string('y', 21)}}"}""");
        await machine.StartAsync();
        SettingProblem[] problems = await UndoAsync(machine.OpenEditor(), CreateId(), earlier: 1);
        Assert.AreEqual("zone: This must have at most 20 characters.", problems.Single().ToString());
        Assert.AreEqual(2, machine.ReadFile()!.Value.Revision);
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
    }

    /// <summary>The other copy of the system can have a version of the service with more settings.</summary>
    [TestMethod]
    public async Task Undo_KeepsWhatThisVersionDoesNotKnow()
    {
        await using SettingsMachine machine = new(_folder);
        WriteVersion(machine, "main.json", 4, """{"zone":"d","sound":"loud"}""");
        WriteVersion(machine, "earlier/main.3.json", 3, """{"zone":"c","sound":"loud"}""");
        WriteVersion(machine, "earlier/main.2.json", 2, """{"zone":"b"}""");
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        Assert.AreEqual("The version 2 has something else for 'sound', which this version of Melody does not know. The other copy of the system can bring it back.", (await UndoAsync(client, CreateId(), earlier: 2)).Single().ToString());

        string id = CreateId();
        Assert.IsEmpty(await UndoAsync(client, id, earlier: 3));
        await EndSavedAsync(machine, client, id);
        Assert.AreEqual((5, """{"zone":"c","sound":"loud"}"""), machine.ReadFile());
    }

    [TestMethod]
    public async Task OtherModes()
    {
        await using SettingsMachine rescue = new(_folder, mode: SettingsMode.Rescue);
        WriteVersion(rescue, "main.json", 2, """{"zone":"b"}""");
        WriteVersion(rescue, "earlier/main.1.json", 1, """{"zone":"a"}""");
        Assert.AreEqual("2:zone 1:", Describe(await GetHistoryAsync(rescue.OpenEditor())));
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => UndoAsync(rescue.OpenEditor(), CreateId(), earlier: 1));

        await using SettingsMachine memory = new(_folder, mode: SettingsMode.InMemory);
        Assert.IsEmpty(await GetHistoryAsync(memory.OpenEditor()));
        await RefusedAsync(JsonRpcErrorCodes.WrongState, () => UndoAsync(memory.OpenEditor(), CreateId(), earlier: 1));
    }
}
