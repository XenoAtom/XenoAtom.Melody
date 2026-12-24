// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The replacement of all that a machine sets for a group, by what a file has.</summary>
[TestClass]
public sealed class SettingsApplyTests
{
    private const string Card = "52:54:00:12:34:56", Other = "52:54:00:00:00:01";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private static async Task<SettingProblem[]> ApplyAsync(ISettings client, string id, string overrides, string? reason = null) =>
        await client.ApplyAsync(new ApplyRequest(id, Clock, (await ReadAsync(client)).View, overrides, reason)).WaitAsync(ManagerHarness.Timeout);

    private static Task<SettingsPreview> PreviewAsync(ISettings client, string overrides) => client.PreviewAsync(Clock, overrides).WaitAsync(ManagerHarness.Timeout);

    private static string Describe(SettingsPreview preview)
    {
        Assert.IsEmpty(preview.Problems, string.Join('|', (IEnumerable<SettingProblem>)preview.Problems));
        return string.Join(' ', preview.Changes.Select(static change => $"{change.Action}:{change.Path}={change.OverrideBefore ?? "-"}>{change.OverrideAfter ?? "-"}"));
    }

    /// <summary>Applies values that the service has to try, and waits until they are saved.</summary>
    private static async Task<SettingsChange> SaveAsync(SettingsMachine machine, ISettings client, string overrides)
    {
        string id = CreateId();
        SettingProblem[] problems = await ApplyAsync(client, id, overrides);
        Assert.IsEmpty(problems, string.Join('|', (IEnumerable<SettingProblem>)problems));
        await UntilAsync(client, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
        return end;
    }

    [TestMethod]
    public async Task Apply_ReplacesAllThatTheMachineSets()
    {
        await using SettingsMachine machine = new(_folder, $$$$"""{"cards":{"{{{{Card}}}}":{"address":"10.0.0.2/8"}}}""");
        machine.Store("""{"zone":"Rome","place":"here"}""");
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        const string file = $$$"""{"cards":{"{{{Card}}}":null,"{{{Other}}}":{"address":"10.0.0.3/8"}},"place":"there"}""";

        SettingsState before = await ReadAsync(client);
        SettingsPreview preview = await PreviewAsync(client, file);
        Assert.AreEqual($$$"""reset:zone="Rome">- set:place="here">"there" remove:cards/{{{Card}}}=->null set:cards/{{{Other}}}=->{"address":"10.0.0.3/8"}""", Describe(preview));
        Assert.AreEqual(("\"Rome\"", "machine"), (preview.Changes[0].Before!.Value, preview.Changes[0].Before!.Source));
        Assert.AreEqual((before.View, 1), ((await ReadAsync(client)).View, machine.ReadFile()!.Value.Revision));
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));

        Assert.AreEqual(2, (await SaveAsync(machine, client, file)).Revision);
        Assert.AreEqual((2, file), machine.ReadFile());
        Assert.AreEqual("", Describe(await PreviewAsync(client, file)));

        // Nothing at all is a value too: the machine then has what the image and the service say.
        Assert.AreEqual(3, (await SaveAsync(machine, client, "{}")).Revision);
        Assert.AreEqual((3, "{}"), machine.ReadFile());
    }

    /// <summary>Somebody can apply the same file again after a connection was lost, so this must not fill the history.</summary>
    [TestMethod]
    public async Task TheSameValues_AreNoNewVersion()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Store("""{"zone":"Rome","place":"here"}""");
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        foreach (string same in (string[])["""{"zone":"Rome","place":"here"}""", """{ "place": "here", "zone": "\u0052ome" }"""])
        {
            string id = CreateId();
            Assert.IsEmpty(await ApplyAsync(client, id, same));
            SettingsChange end = await machine.EndAsync(client, id);
            Assert.AreEqual((SettingsResult.Saved, 1), (end.Result, end.Revision));
        }
        Assert.AreEqual((1, """{"zone":"Rome","place":"here"}"""), machine.ReadFile());
        Assert.HasCount(1, machine.Harness.Launcher.Processes);
    }

    [TestMethod]
    public async Task ReorderingEntriesOrTheirMembers_DoesNotChangeTheFile()
    {
        const string saved = $$$$"""{"cards":{"{{{{Card}}}}":{"address":"10.0.0.1/8","gateway":"10.0.0.2"},"{{{{Other}}}}":null}}""";
        const string reordered = $$$$"""{"cards":{"{{{{Other}}}}":null,"{{{{Card}}}}":{"gateway":"10.0.0.2","address":"10.0.0.1/8"}}}""";
        await using SettingsMachine machine = new(_folder);
        machine.Store(saved);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        Assert.AreEqual("", Describe(await PreviewAsync(client, reordered)));
        string id = CreateId();
        Assert.IsEmpty(await ApplyAsync(client, id, reordered));
        Assert.AreEqual(1, (await machine.EndAsync(client, id)).Revision);
        Assert.AreEqual((1, saved), machine.ReadFile());
        Assert.HasCount(1, machine.Harness.Launcher.Processes);
    }

    [TestMethod]
    public async Task AReplacementCannotChangeAnIntegerToADecimalSpelling()
    {
        await using SettingsMachine machine = new(_folder, members: ReplacedSettings.Members);
        machine.Store("""{"sources":{"one":{"order":1}}}""");
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        Assert.IsNotEmpty(await ApplyAsync(client, CreateId(), """{"sources":{"one":{"order":1.0}}}"""));
        Assert.AreEqual(1, machine.ReadFile()!.Value.Revision);
    }

    [TestMethod]
    public async Task ATrial_BlocksAnotherReplacementAndItsPreview()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        string id = CreateId();
        Assert.IsEmpty(await ApplyAsync(client, id, """{"zone":"Rome"}"""));
        await UntilAsync(client, id, "watching");
        await RefusedAsync(SettingsErrorCodes.Busy, () => ApplyAsync(client, CreateId(), "{}"));
        await RefusedAsync(SettingsErrorCodes.Busy, () => PreviewAsync(client, "{}"));
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(SettingsResult.Saved, (await machine.EndAsync(client, id)).Result);
    }

    [TestMethod]
    public async Task AReplacedNameOnTheCommandLine_CanHideAReplacement()
    {
        await using SettingsMachine machine = new(_folder, members: ReplacedSettings.Members, risk: SettingRisk.LosesConnection, commandLine: [new BootSetting(Clock, "label1", "kernel")])
        {
            Replace = static (_, values) => Task.FromResult(ReplacedSettings.Convert(values)),
        };
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        const string file = """{"label1":"old","label":"new"}""";
        await RefusedAsync(SettingsErrorCodes.Hidden, () => PreviewAsync(client, file));
        await RefusedAsync(SettingsErrorCodes.Hidden, () => ApplyAsync(client, CreateId(), file));
        Assert.IsNull(machine.ReadFile());
    }

    /// <summary>No edit can write the old name of a setting, but a copy of what another machine has saved needs it: another version of the service can still read only this one.</summary>
    [TestMethod]
    public async Task OldAndNewNames_ArriveAsTheyWereSaved()
    {
        const string saved = """{"label1":"a","label":"b","servers1":["b","c"],"cards1":{"e":{"ip":"1"},"f":null},"last1":"d","other":true}""";
        await using SettingsMachine machine = new(_folder, members: ReplacedSettings.Members) { Replace = static (_, values) => Task.FromResult(ReplacedSettings.Convert(values)) };
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();

        SettingsPreview preview = await PreviewAsync(client, saved);
        Assert.IsEmpty(preview.Problems, string.Join('|', (IEnumerable<SettingProblem>)preview.Problems));
        Assert.Contains("label1", preview.Changes.Select(static change => change.Path));
        await SaveAsync(machine, client, saved);
        Assert.AreEqual((1, saved), machine.ReadFile());
        Assert.AreEqual(saved, (await ReadAsync(client)).Overrides);
    }

    [TestMethod]
    [DataRow("", "This is not a JSON object with each name only once.")]
    [DataRow("[]", "This is not a JSON object with each name only once.")]
    [DataRow("null", "This is not a JSON object with each name only once.")]
    [DataRow("""{"zone":"a","zone":"b"}""", "This is not a JSON object with each name only once.")]
    [DataRow("""{"\ud800":"a"}""", "This is not a JSON object with each name only once.")]
    [DataRow("""{"zone":"\ud800"}""", "This is not a JSON object with each name only once.")]
    [DataRow("""{"color":"red"}""", "This version of Melody does not know 'color'. It can neither set it nor replace what this machine has for it.")]
    [DataRow("""{"zone":"012345678901234567890"}""", "zone: This must have at most 20 characters.")]
    [DataRow("""{"zone":"bad"}""", "zone: Not this one.")]
    public async Task WrongValues_ChangeNothing(string overrides, string problem)
    {
        await using SettingsMachine machine = new(_folder) { Check = static (_, values) => values.Contains("bad") ? [new SettingProblem("zone", "Not this one.")] : [] };
        machine.Store("""{"zone":"Rome"}""");
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        Assert.AreEqual(problem, (await ApplyAsync(client, CreateId(), overrides)).Single().ToString());
        SettingsPreview preview = await PreviewAsync(client, overrides);
        Assert.AreEqual((problem, 0), (preview.Problems.Single().ToString(), preview.Changes.Length));
        Assert.AreEqual((1, """{"zone":"Rome"}"""), machine.ReadFile());
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
    }

    /// <summary>The other copy of the system can have a version of the service with more settings.</summary>
    [TestMethod]
    public async Task WhatThisVersionDoesNotKnow_Stays()
    {
        await using SettingsMachine machine = new(_folder);
        machine.Store("""{"zone":"Rome","sound":"loud"}""");
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        const string problem = "This version of Melody does not know 'sound'. It can neither set it nor replace what this machine has for it.";
        foreach (string other in (string[])["""{"zone":"Paris"}""", """{"zone":"Paris","sound":"low"}"""]) Assert.AreEqual(problem, (await ApplyAsync(client, CreateId(), other)).Single().ToString());
        await SaveAsync(machine, client, """{"zone":"Paris","sound":"loud"}""");
        Assert.AreEqual((2, """{"zone":"Paris","sound":"loud"}"""), machine.ReadFile());
    }

    [TestMethod]
    public async Task Refusals_AreThoseOfAnEdit()
    {
        await using (SettingsMachine machine = new(_folder, commandLine: [new BootSetting(Clock, "zone", "Oslo")], risk: SettingRisk.LosesScreen))
        {
            ISettings client = machine.OpenEditor();
            await machine.StartAsync();
            await RefusedAsync(SettingsErrorCodes.Hidden, () => ApplyAsync(client, CreateId(), """{"zone":"Rome"}"""));
            await RefusedAsync(SettingsErrorCodes.Hidden, () => PreviewAsync(client, """{"zone":"Rome"}"""));
            await RefusedAsync(SettingsErrorCodes.OldRevision, () => client.ApplyAsync(new ApplyRequest(CreateId(), Clock, "old", "{}")));
            await RefusedAsync(JsonRpcErrorCodes.NotFound, () => client.ApplyAsync(new ApplyRequest(CreateId(), "sample.none", "old", "{}")));
            await RefusedAsync(JsonRpcErrorCodes.NotFound, () => client.PreviewAsync("sample.none", "{}"));

            await RefusedAsync(JsonRpcErrorCodes.Denied, () => ApplyAsync(machine.OpenAsker(), CreateId(), "{}"));
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => machine.Open(permissions: "propose").ProposeApplyAsync(new ApplyRequest(CreateId(), Clock, "old", "{}")));
            ISettings reader = machine.Open(permissions: "read");
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => ApplyAsync(reader, CreateId(), "{}"));
            Assert.AreEqual("""set:place=->"there" """.TrimEnd(), Describe(await PreviewAsync(reader, """{"place":"there"}""")));
            await RefusedAsync(JsonRpcErrorCodes.Denied, () => machine.Open(permissions: "change").PreviewAsync(Clock, "{}"));
            Assert.IsNull(machine.ReadFile());
        }

        foreach (SettingsMode mode in (SettingsMode[])[SettingsMode.Rescue, SettingsMode.InMemory])
        {
            await using SettingsMachine machine = new(_folder, mode: mode);
            await RefusedAsync(JsonRpcErrorCodes.WrongState, () => ApplyAsync(machine.OpenEditor(), CreateId(), """{"zone":"Rome"}"""));
            await RefusedAsync(JsonRpcErrorCodes.WrongState, () => PreviewAsync(machine.OpenEditor(), """{"zone":"Rome"}"""));
        }
    }

    [TestMethod]
    public async Task TheSameRequest_IsOneChange()
    {
        await using SettingsMachine machine = new(_folder);
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        var request = new ApplyRequest(CreateId(), Clock, (await ReadAsync(client)).View, """{"zone":"Rome"}""", "From a file");
        Assert.IsEmpty(await client.ApplyAsync(request));
        Assert.IsEmpty(await client.ApplyAsync(request));
        await RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.ApplyAsync(request with { Overrides = "{}" }));
        await UntilAsync(client, request.Id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(1, (await machine.EndAsync(client, request.Id)).Revision);
        await foreach (SettingsRevision version in client.GetHistoryAsync(Clock).WithTimeout())
        {
            Assert.AreEqual((1, "sample.editor", "From a file"), (version.Revision, version.By, version.Reason));
            break;
        }
    }

    /// <summary>A file is no way around the person that a group needs.</summary>
    [TestMethod]
    public async Task AGroupThatWeakensSecurity_NeedsAPerson()
    {
        await using SettingsMachine machine = new(_folder, risk: SettingRisk.WeakensSecurity);
        machine.Store("""{"place":"here"}""");
        await machine.StartAsync();
        ISettings person = machine.ConnectPc(Pc('a', "desk")).GetClient<ISettings>(), asker = machine.OpenAsker();
        const string file = """{"zone":"Rome"}""";
        await RefusedAsync(SettingsErrorCodes.NeedsPerson, () => ApplyAsync(person, CreateId(), file));
        Assert.AreEqual("""set:zone=->"Rome" reset:place="here">-""", string.Join(' ', Describe(await PreviewAsync(person, file)).Split(' ').OrderDescending()));

        string view = (await ReadAsync(asker)).View;
        Assert.AreEqual("This changes nothing.", (await asker.ProposeApplyAsync(new ApplyRequest(CreateId(), Clock, view, """{"place":"here"}"""))).Single().ToString());
        Assert.IsEmpty(await asker.ProposeApplyAsync(new ApplyRequest(CreateId(), Clock, view, file, "From a file")));
        SettingsProposal proposal = null!;
        await foreach (SettingsProposal[] open in person.WatchProposalsAsync().WithTimeout())
        {
            proposal = open.Single();
            break;
        }
        SettingsQuestion question = await person.GetProposalAsync(proposal.Number);
        Assert.AreEqual(("From a file", 2), (question.Reason, question.Changes.Length));
        string id = CreateId();
        Assert.IsEmpty(await person.AllowAsync(proposal.Number, question.View, id));
        await UntilAsync(person, id, "watching");
        await machine.Harness.AdvanceAsync(3);
        Assert.AreEqual(2, (await machine.EndAsync(person, id)).Revision);
        Assert.AreEqual((2, file), machine.ReadFile());
    }
}
