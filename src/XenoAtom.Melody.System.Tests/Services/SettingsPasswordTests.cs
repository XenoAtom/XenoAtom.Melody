// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.SystemHost;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Passwords: only the service gets the text, only at its start, and only as long as the password belongs to the same values.</summary>
[TestClass]
public sealed class SettingsPasswordTests
{
    // Nothing else has these texts, so a search finds each copy.
    private const string First = "first-7c1e \"é\\", Second = "second-93ab", Members = $"{TestSettings.Zone}, {TestSettings.Place}, {TestSettings.Password}, {TestSettings.Networks}";
    private const string Set = """{"$secret":true}""", Lost = """{"$secret":false}""";

    private string _folder = null!;

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-passwords-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    private string SecretsFile => Path.Combine(_folder, "state", "secrets", Clock, "main.json");

    private SettingsMachine Create(string image = "{}", SettingsMode mode = SettingsMode.Normal, bool allowsPasswords = true, string members = Members, params BootSetting[] commandLine) =>
        new(_folder, image, hasDisplay: false, commandLine, members: members, mode: mode, allowsPasswords: allowsPasswords);

    private static SettingEdit Edit(string path, string json) => new(path, SettingEditKind.Set, json);

    private static SettingEdit Reset(string path) => new(path, SettingEditKind.Reset);

    private static async Task<(string Id, SettingProblem[] Problems)> TrySetAsync(ISettings client, SettingEdit[] edits, params SettingPassword[] passwords)
    {
        string id = CreateId();
        return (id, await client.SetPasswordsAsync(new PasswordsRequest(id, Clock, (await ReadAsync(client)).View, edits, passwords)).WaitAsync(ManagerHarness.Timeout));
    }

    /// <summary>Sets a password, and waits until it is saved.</summary>
    private static async Task<SettingsChange> SetAsync(SettingsMachine machine, ISettings client, string path, string text, params SettingEdit[] edits)
    {
        (string id, SettingProblem[] problems) = await TrySetAsync(client, edits, new SettingPassword(path, text));
        Assert.IsEmpty(problems, string.Join('|', (IEnumerable<SettingProblem>)problems));
        return await EndSavedAsync(machine, client, id);
    }

    private static async Task<SettingsChange> EndSavedAsync(SettingsMachine machine, ISettings client, string id)
    {
        await foreach (SettingsChange change in client.WatchChangeAsync(id).WithTimeout())
        {
            if (change.Step == "watching") await machine.Harness.AdvanceAsync(3);
        }
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
        return end;
    }

    private static async Task ChangeAsync(SettingsMachine machine, ISettings client, params SettingEdit[] edits) => await EndSavedAsync(machine, client, await BeginAsync(client, edits));

    private static async Task<string> RefusedAsync(ISettings client, params SettingEdit[] edits) =>
        string.Join('|', (IEnumerable<SettingProblem>)await client.ChangeAsync(new SettingsRequest(CreateId(), Clock, (await ReadAsync(client)).View, edits)).WaitAsync(ManagerHarness.Timeout));

    private static string? Find(SettingsState state, string path) => state.Values.SingleOrDefault(value => value.Path == path)?.Value;

    /// <summary>Gets what the last process has got at its start.</summary>
    private static JsonNode Started(SettingsMachine machine) => JsonNode.Parse(machine.Harness.Launcher.Last(Clock).StartSettings![Clock])!;

    private bool DiskHas(string text, string below = "") => Directory.EnumerateFiles(Path.Combine(_folder, "state", below), "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
        .Any(file => File.ReadAllBytes(file).AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0);

    /// <summary>System gives the text only at the start. The service has it already, so a change of its own only says that it stays.</summary>
    [TestMethod]
    public async Task AChangeOfTheServiceItself_NeverHasTheText()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await SetAsync(machine, client, "password", First);

        // It cannot set one, and cannot take the one that is there to another zone.
        foreach (SettingEdit edit in (SettingEdit[])[Edit("password", "\"another-52d8\""), Edit("password", """{"$secret":1}"""), Edit("zone", "\"Paris\"")])
        {
            ServiceSettingsAnswer refusal = await machine.ChangeOwnAsync([edit]);
            Assert.AreEqual(("password", null), (refusal.Problems.Single().Path, refusal.Values));
            Assert.DoesNotContain("another-52d8", refusal.Problems.Single().Text);
        }

        machine.Checks.Clear();
        ServiceSettingsAnswer answer = await machine.ChangeOwnAsync([Edit("place", "\"Desk\"")]);
        Assert.AreEqual("""{"place":"Desk","password":{"$secret":true}}""", answer.Values);
        Assert.IsTrue(machine.Checks.TrueForAll(static values => !values.Contains("first")));
        await SaveOwnAsync();
        Assert.AreEqual("""{"password":{"$secret":1},"place":"Desk"}""", machine.ReadFile()!.Value.Values);

        // It can remove it. Then nobody has the text any more.
        answer = await machine.ChangeOwnAsync([Edit("password", "null")]);
        Assert.AreEqual("""{"place":"Desk","password":null}""", answer.Values);
        await SaveOwnAsync();
        Assert.AreEqual("""{"password":null,"place":"Desk"}""", machine.ReadFile()!.Value.Values);
        Assert.IsFalse(DiskHas("first-7c1e"));
        Assert.AreEqual(2, machine.Harness.Launcher.Count(Clock), "Only the password has needed a new start.");

        async Task SaveOwnAsync()
        {
            await machine.UseOwnAsync();
            await machine.Harness.AdvanceAsync(3);
            while (await machine.Harness.RunAsync(_ => machine.Gate.Busy) is not null) await Task.Delay(1);
        }
    }

    [TestMethod]
    public async Task AServiceCannotBringBackAPasswordItDidNotGetAtStart()
    {
        await using (SettingsMachine before = Create(image: """{"zone":"Rome"}"""))
        {
            await before.StartAsync();
            await SetAsync(before, before.OpenEditor(), "password", First);
        }

        // The image has a different default now. Only a new start can give the process the text again.
        await using SettingsMachine machine = Create(image: """{"zone":"Paris"}""");
        Assert.AreEqual($$"""{"zone":"Paris","password":{{Lost}}}""", await machine.StartAsync());
        ServiceSettingsAnswer answer = await machine.ChangeOwnAsync([Edit("zone", "\"Rome\"")]);
        Assert.AreEqual("password", Assert.ContainsSingle(answer.Problems).Path);
        Assert.IsNull(answer.Values);
        await ChangeAsync(machine, machine.OpenEditor(), Edit("zone", "\"Rome\""));
        Assert.AreEqual(First, Started(machine)["password"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task OnlyTheServiceGetsTheText_AndOnlyAtItsStart()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        SettingsChange end = await SetAsync(machine, client, "password", First);
        Assert.IsNull(end.Notice);

        // The service has it, and has checked only that there is one.
        Assert.AreEqual(First, Started(machine)["password"]!.GetValue<string>());
        CollectionAssert.AreEqual((string[])[$$"""{"password":{{Set}}}""", $$"""{"password":{{Set}}}"""], machine.Checks);
        Assert.AreEqual((1, """{"password":{"$secret":1}}"""), machine.ReadFile());

        // Nobody else sees more than that.
        SettingsState state = await ReadAsync(client);
        Assert.AreEqual($$"""{"password":{{Set}}}""", state.Overrides);
        Assert.AreEqual(Set, Find(state, "password"));
        Assert.IsEmpty(state.Problems);
        Assert.DoesNotContain("7c1e", JsonSerializer.Serialize(state, SettingsJson.Default.SettingsState));
        Assert.IsFalse(DiskHas("7c1e", "settings"));
        Assert.IsTrue(DiskHas("7c1e", "secrets"));

        // Also after the next start of the machine.
        await using SettingsMachine next = Create();
        Assert.AreEqual(First, JsonNode.Parse(await next.StartAsync())!["password"]!.GetValue<string>());

        // Another password is another value, so the service starts again with it. The old text is gone.
        await SetAsync(machine, client, "password", Second);
        Assert.AreEqual(Second, Started(machine)["password"]!.GetValue<string>());
        Assert.AreEqual((2, """{"password":{"$secret":2}}"""), machine.ReadFile());
        Assert.IsFalse(DiskHas("7c1e"));

        await ChangeAsync(machine, client, Reset("password"));
        Assert.AreEqual("{}", Started(machine).ToJsonString());
        Assert.IsFalse(DiskHas(Second));
    }

    [TestMethod]
    public async Task ANewEntry_GetsItsPasswordInTheSameChange()
    {
        await using SettingsMachine machine = Create(image: """{ "networks": { "guest": { "ssid": "Guest", "isOpen": true } } }""");
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await SetAsync(machine, client, "networks/home/password", First, Edit("networks/home", """{"ssid":"Home"}"""), Edit("place", "\"here\""));
        Assert.AreEqual(First, Started(machine)["networks"]!["home"]!["password"]!.GetValue<string>());
        Assert.AreEqual((1, """{"networks":{"home":{"ssid":"Home","password":{"$secret":1}}},"place":"here"}"""), machine.ReadFile());
        Assert.AreEqual(Set, Find(await ReadAsync(client), "networks/home/password"));

        // An entry of the image comes to this machine as a whole.
        await SetAsync(machine, client, "networks/guest/password", Second);
        Assert.AreEqual((2, """{"networks":{"home":{"ssid":"Home","password":{"$secret":1}},"guest":{"ssid":"Guest","isOpen":true,"password":{"$secret":2}}},"place":"here"}"""), machine.ReadFile());
        Assert.AreEqual((First, Second), (Started(machine)["networks"]!["home"]!["password"]!.GetValue<string>(), Started(machine)["networks"]!["guest"]!["password"]!.GetValue<string>()));

        // Without the entry, its password is gone. The other one stays.
        await ChangeAsync(machine, client, new SettingEdit("networks/home", SettingEditKind.Remove));
        Assert.IsFalse(DiskHas("7c1e"));
        Assert.IsTrue(DiskHas(Second, "secrets"));
    }

    [TestMethod]
    [DataRow("password", "", "password: A password cannot be empty. Set it to null when there is none.")]
    [DataRow("password", "first-7c1e\n", "password: A password cannot have a control character.")]
    [DataRow("networks/home/password", "7c1e", "networks/home/password: This password must have 8 to 63 characters.")]
    [DataRow("zone", "first-7c1e", "zone: This is not a password, so everybody could read it later. Set it as each other setting.")]
    [DataRow("networks/home", "first-7c1e", "networks/home: This is not a password, so everybody could read it later. Set it as each other setting.")]
    [DataRow("none", "first-7c1e", "none: There is no such setting. There are: zone, place, password, networks.")]
    [DataRow("networks/other/password", "first-7c1e", "networks/other/ssid: This is missing. Each entry needs it.")]
    public async Task WhatCannotBeAPassword_IsRefusedWithoutItsText(string path, string text, string problem)
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        (_, SettingProblem[] problems) = await TrySetAsync(client, [Edit("networks/home", """{"ssid":"Home"}""")], new SettingPassword(path, text));
        Assert.AreEqual(problem, string.Join('|', (IEnumerable<SettingProblem>)problems));
        Assert.HasCount(1, machine.Harness.Launcher.Processes);
        Assert.IsFalse(Directory.Exists(Path.Combine(_folder, "state", "secrets")));
    }

    [TestMethod]
    public async Task ARequestWithoutAPassword_OrWithTheSameOneTwice_IsRefused()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => TrySetAsync(client, [Edit("zone", "\"Rome\"")]));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => TrySetAsync(client, [], null!, null!));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => TrySetAsync(client, [], [.. Enumerable.Range(0, SettingsManager.MaxEdits + 1).Select(static i => new SettingPassword($"networks/{i}/password", Second))]));
        (_, SettingProblem[] problems) = await TrySetAsync(client, [], new SettingPassword("password", First), new SettingPassword("password", Second));
        Assert.AreEqual("password: Another edit changes the same.", string.Join('|', (IEnumerable<SettingProblem>)problems));
    }

    [TestMethod]
    public async Task ItNeedsTheRightsToReadAndToChange()
    {
        await using SettingsMachine machine = Create();
        string view = (await machine.ReadAsync()).View;
        foreach (string[] permissions in (string[][])[["change"], ["read"], ["read", "propose"]])
            await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.Denied, () => machine.Open("sample.editor", permissions).SetPasswordsAsync(new PasswordsRequest(CreateId(), Clock, view, [], [new SettingPassword("password", First)])));
    }

    [TestMethod]
    [DataRow("password", "\"first-7c1e\"")]
    [DataRow("networks/home", """{"ssid":"Home","password":"first-7c1e"}""")]
    public async Task AnyOtherMethod_RefusesAText(string path, string json)
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        string expected = path == "password" ? path : "networks/home/password";
        foreach (SettingProblem[] problems in await TryAllAsync(machine, client, Edit(path, json)))
        {
            Assert.HasCount(1, problems);
            Assert.AreEqual(expected, problems[0].Path);
            Assert.StartsWith("This is a password. Its text cannot be here", problems[0].Text);
        }
        Assert.IsEmpty(machine.Checks);
    }

    [TestMethod]
    public async Task ANumberOfAPassword_IsNeverAccepted()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await SetAsync(machine, client, "networks/home/password", First, Edit("networks/home", """{"ssid":"Home"}"""));
        machine.Checks.Clear();

        // Neither at another place, nor where it is now.
        foreach (SettingEdit edit in (SettingEdit[])[Edit("password", """{"$secret":1}"""), Edit("networks/evil", """{"ssid":"Evil","password":{"$secret":1}}"""), Edit("networks/home/password", """{"$secret":1}"""), Edit("password", """{ "$secret" : 7 }""")])
        {
            foreach (SettingProblem[] problems in await TryAllAsync(machine, client, edit))
            {
                Assert.HasCount(1, problems);
                Assert.AreEqual("""Only System uses the numbers of passwords. { "$secret": true } says that the present password stays.""", problems[0].Text);
            }
        }
        Assert.IsEmpty(machine.Checks);
        Assert.AreEqual(1, machine.ReadFile()!.Value.Revision);
    }

    /// <summary>Sends the same change over each way that a client has.</summary>
    private static async Task<SettingProblem[][]> TryAllAsync(SettingsMachine machine, ISettings client, SettingEdit edit)
    {
        SettingsState state = await ReadAsync(client);
        JsonObject overrides = JsonNode.Parse(state.Overrides)!.AsObject();
        string[] names = edit.Path.Split('/');
        JsonObject parent = overrides;
        foreach (string name in names[..^1])
        {
            if (parent[name] is not JsonObject) parent[name] = new JsonObject();
            parent = parent[name]!.AsObject();
        }
        parent[names[^1]] = JsonNode.Parse(edit.Value!);
        string all = overrides.ToJsonString();
        ISettings asker = machine.OpenAsker();
        return
        [
            await client.ChangeAsync(new SettingsRequest(CreateId(), Clock, state.View, [edit])).WaitAsync(ManagerHarness.Timeout),
            await client.CheckAsync(Clock, [edit]).WaitAsync(ManagerHarness.Timeout),
            await asker.ProposeAsync(new SettingsRequest(CreateId(), Clock, state.View, [edit])).WaitAsync(ManagerHarness.Timeout),
            await client.SetPasswordsAsync(new PasswordsRequest(CreateId(), Clock, state.View, [edit], [new SettingPassword("networks/home/password", Second)])).WaitAsync(ManagerHarness.Timeout),
            await client.ApplyAsync(new ApplyRequest(CreateId(), Clock, state.View, all)).WaitAsync(ManagerHarness.Timeout),
            (await client.PreviewAsync(Clock, all).WaitAsync(ManagerHarness.Timeout)).Problems,
            await asker.ProposeApplyAsync(new ApplyRequest(CreateId(), Clock, state.View, all)).WaitAsync(ManagerHarness.Timeout),
        ];
    }

    [TestMethod]
    public async Task WhatThePasswordBelongsTo_CannotChangeWithoutIt()
    {
        const string Entry = "This password was set for another 'ssid' and 'isOpen' than now. Set it again together with 'ssid' and 'isOpen', or set it to null if there is none.";
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await SetAsync(machine, client, "password", First, Edit("zone", "\"Rome\""));
        await SetAsync(machine, client, "networks/home/password", Second, Edit("networks/home", """{"ssid":"Home"}"""));
        machine.Checks.Clear();

        const string Zone = "password: This password was set for another 'zone' than now. Set it again together with 'zone', or set it to null if there is none.";
        Assert.AreEqual(Zone, await RefusedAsync(client, Edit("zone", "\"Evil\"")));
        Assert.AreEqual(Zone, await RefusedAsync(client, Reset("zone")));
        Assert.AreEqual($"networks/home/password: {Entry}", await RefusedAsync(client, Edit("networks/home/ssid", "\"Evil\"")));
        Assert.AreEqual($"networks/home/password: {Entry}", await RefusedAsync(client, Edit("networks/home", $$"""{"ssid":"Evil","password":{{Set}}}""")));
        Assert.AreEqual($"networks/home/password: {Entry}", await RefusedAsync(client, Edit("networks/home/isOpen", "true")));

        // A mark does not take a password to another place either.
        const string None = "There is no password here that could stay. A person can set one, for example with 'melody settings set'. Without a password, this is null.";
        Assert.AreEqual($"networks/evil/password: {None}", await RefusedAsync(client, Edit("networks/evil", $$"""{"ssid":"Home","password":{{Set}}}""")));
        SettingsState state = await ReadAsync(client);
        SettingsPreview preview = await client.PreviewAsync(Clock, state.Overrides.Replace("Home", "Evil"));
        Assert.AreEqual($"networks/home/password: {Entry}", string.Join('|', (IEnumerable<SettingProblem>)preview.Problems));
        Assert.AreEqual($"networks/evil/password: {None}", string.Join('|', (IEnumerable<SettingProblem>)(await client.PreviewAsync(Clock, state.Overrides.Replace("\"home\"", "\"evil\""))).Problems));
        Assert.AreEqual(Zone, string.Join('|', (IEnumerable<SettingProblem>)await machine.OpenAsker().ProposeAsync(new SettingsRequest(CreateId(), Clock, state.View, [Edit("zone", "\"Evil\"")]))));
        Assert.IsEmpty(machine.Checks);

        // Everything else can change, and so can the same values with a new password, or without any.
        await ChangeAsync(machine, client, Edit("place", "\"here\""), Edit("networks/home", $$"""{"password":{{Set}},"ssid":"Home","isOpen":false}"""));
        Assert.AreEqual((First, Second), (Started(machine)["password"]!.GetValue<string>(), Started(machine)["networks"]!["home"]!["password"]!.GetValue<string>()));
        await SetAsync(machine, client, "password", "third-5d20", Edit("zone", "\"Paris\""));
        Assert.AreEqual(("Paris", "third-5d20"), (Started(machine)["zone"]!.GetValue<string>(), Started(machine)["password"]!.GetValue<string>()));
        await ChangeAsync(machine, client, Edit("networks/home/ssid", "\"Open\""), Edit("networks/home/password", "null"));
        Assert.IsNull(Started(machine)["networks"]!["home"]!["password"]);
        Assert.IsFalse(DiskHas("7c1e") || DiskHas(Second));
    }

    [TestMethod]
    public async Task AFileWithSettings_KeepsThePasswords()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await SetAsync(machine, client, "networks/home/password", First, Edit("networks/home", """{"ssid":"Home"}"""));

        // The export of today changes nothing. The next one changes another setting only.
        SettingsState state = await ReadAsync(client);
        Assert.IsEmpty((await client.PreviewAsync(Clock, state.Overrides)).Changes);
        string all = $$$"""{ "place": "there", "networks": { "home": { "password": { "$secret": true }, "ssid": "Home" } } }""";
        SettingsPreview preview = await client.PreviewAsync(Clock, all);
        Assert.IsEmpty(preview.Problems);
        Assert.AreEqual("place", string.Join(' ', preview.Changes.Select(static change => change.Path)));
        string id = CreateId();
        Assert.IsEmpty(await client.ApplyAsync(new ApplyRequest(id, Clock, state.View, all)));
        await EndSavedAsync(machine, client, id);
        Assert.AreEqual(First, Started(machine)["networks"]!["home"]!["password"]!.GetValue<string>());

        // Without the mark, the password goes. Whoever allows it sees that.
        preview = await client.PreviewAsync(Clock, """{ "networks": { "home": { "ssid": "Home" } } }""");
        SettingDifference difference = preview.Changes.Single(static change => change.Path == "networks/home");
        Assert.AreEqual($$"""{"password":{{Set}},"ssid":"Home"}""", difference.OverrideBefore);
        Assert.AreEqual("""{"ssid":"Home"}""", difference.OverrideAfter);
        Assert.DoesNotContain("7c1e", JsonSerializer.Serialize(preview, SettingsJson.Default.SettingsPreview));
    }

    [TestMethod]
    public async Task Undo_UsesThePasswordOfToday_WhenItStillFits()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await ChangeAsync(machine, client, Edit("zone", "\"Rome\""));
        await SetAsync(machine, client, "password", First);
        await SetAsync(machine, client, "password", Second, Edit("place", "\"here\""));
        await SetAsync(machine, client, "password", "third-5d20", Edit("zone", "\"Paris\""));

        // The third version has another zone.
        Assert.AreEqual("password: This password was set for another 'zone' than now. Set it again together with 'zone', or set it to null if there is none.", await UndoAsync(2, isRefused: true));
        await SetAsync(machine, client, "password", "fourth-88f1", Edit("zone", "\"Rome\""));
        Assert.AreEqual("System does not keep earlier passwords, so the present ones stay.", await UndoAsync(2));
        Assert.AreEqual("""{"zone":"Rome","password":"fourth-88f1"}""", Started(machine).ToJsonString());

        // The first version had none, and that is what a person has chosen then.
        Assert.IsNull(await UndoAsync(1));
        Assert.AreEqual("""{"zone":"Rome"}""", Started(machine).ToJsonString());
        Assert.IsFalse(DiskHas("fourth-88f1"));
        Assert.AreEqual("password: The version 2 had a password here that System does not have any more. Set the other values again instead, and type the password.", await UndoAsync(2, isRefused: true));

        async Task<string?> UndoAsync(int earlier, bool isRefused = false)
        {
            string id = CreateId();
            SettingProblem[] problems = await client.UndoAsync(new UndoRequest(id, Clock, (await ReadAsync(client)).View, earlier));
            Assert.AreEqual(isRefused, problems.Length > 0, string.Join('|', (IEnumerable<SettingProblem>)problems));
            return isRefused ? string.Join('|', (IEnumerable<SettingProblem>)problems) : (await EndSavedAsync(machine, client, id)).Notice;
        }
    }

    [TestMethod]
    public async Task APasswordThatDoesNotWork_LeavesTheOldOne()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        await SetAsync(machine, client, "password", First);

        // The service ends with it. The text was never on the disk.
        (string id, SettingProblem[] problems) = await TrySetAsync(client, [], new SettingPassword("password", Second));
        Assert.IsEmpty(problems);
        await UntilAsync(client, id, "watching");
        Assert.AreEqual(Second, Started(machine)["password"]!.GetValue<string>());
        Assert.AreEqual(Set, Find(await ReadAsync(client), "password"));
        Assert.IsFalse(DiskHas(Second));
        await machine.Harness.ProcessAsync(Clock, static process => process.End(signal: 11));
        await AdvanceUntilEndAsync(machine, client, id);
        SettingsChange end = await machine.EndAsync(client, id);
        Assert.AreEqual(SettingsResult.Undone, end.Result);
        Assert.DoesNotContain(Second, JsonSerializer.Serialize(end, SettingsJson.Default.SettingsChange));
        Assert.AreEqual(First, Started(machine)["password"]!.GetValue<string>());
        Assert.IsFalse(DiskHas(Second));

        // The disk fails.
        foreach (SettingsSaveStep step in (SettingsSaveStep[])[SettingsSaveStep.Secrets, SettingsSaveStep.Archive, SettingsSaveStep.Write])
        {
            machine.OnSave = now =>
            {
                if (now == step) throw new IOException("The test lets it fail.");
            };
            (id, _) = await TrySetAsync(client, [], new SettingPassword("password", Second));
            await UntilAsync(client, id, "watching");
            await machine.Harness.AdvanceAsync(3);
            Assert.AreEqual(SettingsResult.Undone, (await machine.EndAsync(client, id)).Result, $"{step}");
            Assert.AreEqual(First, Started(machine)["password"]!.GetValue<string>(), $"{step}");
            Assert.IsFalse(DiskHas(Second), $"{step}");
        }

        // The numbers of the failed ones are gone too.
        machine.OnSave = null;
        await SetAsync(machine, client, "password", Second);
        Assert.AreEqual(Second, Started(machine)["password"]!.GetValue<string>());
        Assert.AreEqual((2, """{"password":{"$secret":4}}"""), machine.ReadFile());
    }

    [TestMethod]
    public async Task AChangeCannotMoveALostPasswordToOtherValues()
    {
        await using (SettingsMachine before = Create())
        {
            await before.StartAsync();
            await SetAsync(before, before.OpenEditor(), "password", First, Edit("zone", "\"Rome\""));
            await SetAsync(before, before.OpenEditor(), "networks/home/password", Second, Edit("networks/home", """{"ssid":"Home"}"""));
        }
        File.Delete(SecretsFile);
        await using SettingsMachine machine = Create();
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        SettingsState state = await ReadAsync(client);
        Assert.AreEqual("networks/home/password", Assert.ContainsSingle((await client.PreviewAsync(Clock, state.Overrides.Replace("Home", "Guest"))).Problems).Path);
        Assert.StartsWith("password:", await RefusedAsync(client, Reset("zone")));
        await ChangeAsync(machine, client, Reset("zone"), Edit("password", "null"));
    }

    /// <summary>The settings page changes one setting at a time, so a person gets to another account in three steps. No step depends on the text of the old password.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task WhatThePasswordBelongsTo_CanChangeAfterAReset(bool isLost)
    {
        await using (SettingsMachine before = Create())
        {
            await before.StartAsync();
            await SetAsync(before, before.OpenEditor(), "password", First, Edit("zone", "\"Rome\""));
        }
        if (isLost) File.Delete(SecretsFile);
        await using SettingsMachine machine = Create();
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        Assert.AreEqual(isLost ? Lost : Set, JsonNode.Parse((await ReadAsync(client)).Overrides)!["password"]!.ToJsonString());
        Assert.StartsWith("password:", await RefusedAsync(client, Edit("zone", "\"Paris\"")));
        await ChangeAsync(machine, client, Reset("password"));
        await ChangeAsync(machine, client, Edit("zone", "\"Paris\""));
        Assert.IsNull(Started(machine)["password"]);
        await SetAsync(machine, client, "password", Second);
        Assert.AreEqual(("Paris", Second), (Started(machine)["zone"]!.GetValue<string>(), Started(machine)["password"]!.GetValue<string>()));
        Assert.IsEmpty((await ReadAsync(client)).Problems);
    }

    [TestMethod]
    public async Task APreviewShowsTheSameLostPasswordAsTheGroup()
    {
        await using (SettingsMachine before = Create())
        {
            await before.StartAsync();
            await SetAsync(before, before.OpenEditor(), "password", First);
        }
        File.Delete(SecretsFile);
        await using SettingsMachine machine = Create();
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        SettingsPreview preview = await client.PreviewAsync(Clock, "{}");
        Assert.AreEqual(Lost, Assert.ContainsSingle(preview.Changes).OverrideBefore);
    }

    [TestMethod]
    public async Task AFormerTextSettingIsNotShownAsAPassword()
    {
        await using SettingsMachine machine = Create();
        machine.Store("""{"password":"old-value"}""");
        Assert.AreEqual($$"""{"password":{{Lost}}}""", await machine.StartAsync());
        ISettings client = machine.OpenEditor();
        SettingsState state = await ReadAsync(client);
        Assert.AreEqual($$"""{"password":{{Lost}}}""", state.Overrides);
        Assert.AreEqual(Lost, Assert.ContainsSingle((await client.PreviewAsync(Clock, "{}")).Changes).OverrideBefore);
    }

    [TestMethod]
    public async Task ALostPassword_IsNotTheSameAsNone()
    {
        const string Problem = "What this machine sets does not count: System does not have this password any more. Set it again.";
        await using (SettingsMachine before = Create())
        {
            ISettings editor = before.OpenEditor();
            await before.StartAsync();
            await SetAsync(before, editor, "password", First);
            await SetAsync(before, editor, "networks/home/password", Second, Edit("networks/home", """{"ssid":"Home"}"""), Edit("networks/open", """{"ssid":"Open","isOpen":true}"""));
        }
        File.Delete(SecretsFile);

        // The image has an entry with the same key. It has no password, so it does not count either.
        await using SettingsMachine machine = Create(image: """{ "networks": { "home": { "ssid": "Home" }, "guest": { "ssid": "Guest" } } }""");
        ISettings client = machine.OpenEditor();
        Assert.AreEqual($$$"""{"networks":{"guest":{"ssid":"Guest"},"open":{"ssid":"Open","isOpen":true}},"password":{{{Lost}}}}""", Sort(await machine.StartAsync()));
        SettingsState state = await ReadAsync(client);
        Assert.AreEqual($"networks/home/password: {Problem}|password: {Problem}", string.Join('|', (IEnumerable<SettingProblem>)state.Problems));
        Assert.AreEqual(Lost, Find(state, "password"));
        Assert.IsNull(Find(state, "networks/home/ssid"));
        JsonNode overrides = JsonNode.Parse(state.Overrides)!;
        Assert.AreEqual((Lost, Lost), (overrides["password"]!.ToJsonString(), overrides["networks"]!["home"]!["password"]!.ToJsonString()));

        // It does not stand in the way of another change, also when a client sends back what it sees.
        await ChangeAsync(machine, client, Edit("place", "\"here\""));
        Assert.IsEmpty((await client.PreviewAsync(Clock, (await ReadAsync(client)).Overrides)).Changes);
        Assert.AreEqual("""{"$secret":2}""", JsonNode.Parse(machine.ReadFile()!.Value.Values)!["networks"]!["home"]!["password"]!.ToJsonString());

        // Another password never gets the number of a lost one.
        await SetAsync(machine, client, "password", "third-5d20");
        Assert.AreEqual("""{"$secret":3}""", JsonNode.Parse(machine.ReadFile()!.Value.Values)!["password"]!.ToJsonString());
        Assert.AreEqual("third-5d20", Started(machine)["password"]!.GetValue<string>());
        await SetAsync(machine, client, "networks/home/password", Second);
        Assert.IsEmpty((await ReadAsync(client)).Problems);
        Assert.AreEqual(Second, Started(machine)["networks"]!["home"]!["password"]!.GetValue<string>());

        static string Sort(string json) => new JsonObject(JsonNode.Parse(json)!.AsObject().OrderBy(static item => item.Key, StringComparer.Ordinal).Select(static item => KeyValuePair.Create(item.Key, item.Value?.DeepClone()))).ToJsonString();
    }

    [TestMethod]
    public async Task ADamagedFileWithSettings_DoesNotMakeAPasswordNone()
    {
        await using (SettingsMachine before = Create())
        {
            await before.StartAsync();
            await SetAsync(before, before.OpenEditor(), "password", First);
        }

        // The version before the first one counts, and it has no password.
        File.WriteAllText(Path.Combine(_folder, "state", "settings", Clock, "main.json"), "{");
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        Assert.AreEqual($$"""{"password":{{Lost}}}""", await machine.StartAsync());
        SettingsState state = await ReadAsync(client);
        Assert.IsTrue(state.IsUncertain);
        Assert.AreEqual((Lost, "machine"), state.Values.Where(static value => value.Path == "password").Select(static value => (value.Value, value.Source)).Single());

        // As soon as a person has set something, it is certain again.
        await ChangeAsync(machine, client, Edit("place", "\"here\""));
        Assert.AreEqual("""{"place":"here"}""", Started(machine).ToJsonString());
        Assert.IsFalse(DiskHas("7c1e"));
    }

    [TestMethod]
    public async Task NoPasswordNumbersLeft_IsKnownBeforeTyping()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SecretsFile)!);
        File.WriteAllText(SecretsFile, """{"format":1,"service":"sample.clock","group":"sample.clock","owner":"image","last":1000000000,"secrets":{}}""");
        await using SettingsMachine machine = Create();
        await machine.StartAsync();
        ISettings client = machine.OpenEditor();
        SettingsState state = await ReadAsync(client);
        JsonRpcException refusal = await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => TrySetAsync(client, [], new SettingPassword("password", First)));
        Assert.AreEqual(refusal.Message, state.NoPasswords);
        Assert.IsFalse(state.IsReadOnly);
    }

    [TestMethod]
    public async Task TheKernelCommandLine_DoesNotTakeAPasswordToOtherValues()
    {
        await using (SettingsMachine before = Create())
        {
            await before.StartAsync();
            await SetAsync(before, before.OpenEditor(), "password", First, Edit("zone", "\"Rome\""));
        }
        await using (SettingsMachine machine = Create(commandLine: new BootSetting(Clock, "zone", "Evil")))
        {
            ISettings client = machine.OpenEditor();
            Assert.AreEqual($$"""{"zone":"Evil","password":{{Lost}}}""", await machine.StartAsync());
            (_, SettingProblem[] problems) = await TrySetAsync(client, [], new SettingPassword("password", Second));
            Assert.AreEqual("password: The kernel command line of this start sets something to which this password belongs. Set the password after a start without it.", string.Join('|', (IEnumerable<SettingProblem>)problems));

            // Another setting can change, and the password is still that of Rome.
            await ChangeAsync(machine, client, Edit("place", "\"here\""));
        }
        await using SettingsMachine after = Create();
        Assert.AreEqual(First, JsonNode.Parse(await after.StartAsync())!["password"]!.GetValue<string>());

        // It cannot name a password itself.
        await using SettingsMachine other = Create(commandLine: [new BootSetting(Clock, "networks/evil", """{"ssid":"Evil","password":{"$secret":1}}"""), new BootSetting(Clock, "networks/bad", """{"ssid":"Bad","password":"first-7c1e"}""")]);
        Assert.DoesNotContain("evil", await other.StartAsync());
        Assert.DoesNotContain("bad", other.Harness.Launcher.Last(Clock).StartSettings![Clock]);
    }

    [TestMethod]
    [DataRow("grant", "The image does not allow sample.clock to have a password.")]
    [DataRow("deployed", "The version of sample.clock that runs was deployed from the PC, so it gets no password of this machine.")]
    [DataRow("package", null)]
    public async Task AnotherVersionOfTheService_GetsNoPassword(string version, string? reason)
    {
        await using (SettingsMachine before = Create())
        {
            await before.StartAsync();
            await SetAsync(before, before.OpenEditor(), "password", First);
        }
        string files = Describe();
        await using SettingsMachine machine = Create(allowsPasswords: version != "grant");
        if (version == "deployed") machine.Owner = new("image", IsTemporary: true);
        if (version == "package") machine.Owner = new("nuget.org/Somebody", IsTemporary: false);
        ISettings client = machine.OpenEditor();
        Assert.AreEqual(reason is null ? "{}" : $$"""{"password":{{Lost}}}""", await machine.StartAsync());
        SettingsState state = await ReadAsync(client);
        Assert.DoesNotContain("7c1e", JsonSerializer.Serialize(state, SettingsJson.Default.SettingsState));
        if (reason is not null) Assert.Contains(reason, state.Problems.Single().Text);

        // A client knows it before somebody types a password.
        Assert.AreEqual(reason ?? "The image does not allow sample.clock to have a password.", state.NoPasswords);
        Assert.AreEqual(version == "deployed", state.IsReadOnly);
        JsonRpcException exception = await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => TrySetAsync(client, [], new SettingPassword("password", Second)));
        Assert.DoesNotContain(Second, exception.Message);
        Assert.AreEqual(files, Describe(), "The password of the first one stays.");
        Assert.IsFalse(machine.Harness.Launcher.Processes.Exists(static process => process.StartSettings![Clock].Contains("7c1e")));

        string Describe() => string.Join('|', Directory.GetFiles(Path.Combine(_folder, "state"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(static file => $"{file} {File.ReadAllText(file)}"));
    }

    /// <summary>After an update, the version from before can come back. It has neither the setting nor the right.</summary>
    [TestMethod]
    [DataRow("place", "\"Hall\"")]
    [DataRow("zone", "\"CET\"")]
    public async Task AnEarlierVersion_KeepsThePasswordWithoutShowingIt(string changed, string value)
    {
        await using (SettingsMachine newer = Create())
        {
            await newer.StartAsync();
            await SetAsync(newer, newer.OpenEditor(), "password", First, Edit("zone", "\"UTC\""));
        }
        string secrets = File.ReadAllText(SecretsFile);
        await using (SettingsMachine earlier = Create(allowsPasswords: false, members: $"{TestSettings.Zone}, {TestSettings.Place}"))
        {
            ISettings client = earlier.OpenEditor();
            Assert.AreEqual("""{"zone":"UTC"}""", await earlier.StartAsync());
            await ChangeAsync(earlier, client, Edit(changed, value));
            SettingsState state = await ReadAsync(client);
            Assert.DoesNotContain("7c1e", JsonSerializer.Serialize(state, SettingsJson.Default.SettingsState));
            Assert.AreEqual(("password", "What this machine sets does not count: There is no such setting."), (state.Problems.Single().Path, state.Problems.Single().Text));
        }
        Assert.AreEqual(secrets, File.ReadAllText(SecretsFile));

        // When the earlier version has changed what the password is for, nobody gets it for the other value.
        await using SettingsMachine again = Create();
        Assert.AreEqual(changed == "zone" ? $$"""{"zone":"CET","password":{{Lost}}}""" : $$"""{"zone":"UTC","place":"Hall","password":{{JsonSerializer.Serialize(First)}}}""", await again.StartAsync());
    }

    [TestMethod]
    public async Task AnotherOwnerDuringTheStart_GetsNoPassword()
    {
        await using SettingsMachine machine = Create();
        await machine.StartAsync();
        await SetAsync(machine, machine.OpenEditor(), "password", First);
        await machine.StopAsync();
        machine.Check = (_, _) =>
        {
            // The deployment ends the start, or takes the right away before the text goes out.
            machine.Owner = new("image", IsTemporary: true);
            return [];
        };
        Task start = await machine.Harness.RunAsync(static manager => manager.StartAsync(Clock, "test"));
        Assert.EndsWith("sample.clock belongs to another owner now, and so do its settings.", await ManagerHarness.GetFailureAsync(start));
        Assert.IsNull(machine.Harness.Launcher.Last(Clock).StartSettings);
        await machine.Harness.ProcessAsync(Clock, static process => process.End(exitCode: 1));

        // The next process is a start of the other version.
        Assert.AreEqual($$"""{"password":{{Lost}}}""", await machine.StartAsync());
    }

    [TestMethod]
    public async Task TheRescueMode_TellsThatThereIsAPassword_AndCanOnlyResetIt()
    {
        await using (SettingsMachine before = Create())
        {
            await before.StartAsync();
            await SetAsync(before, before.OpenEditor(), "password", First, Edit("zone", "\"Rome\""));
        }
        await using SettingsMachine machine = Create(mode: SettingsMode.Rescue);
        ISettings client = machine.OpenEditor();

        // Without it, the service would do its work for everybody.
        Assert.AreEqual($$"""{"password":{{Lost}}}""", await machine.StartAsync());
        Assert.AreEqual($$"""{"zone":"Rome","password":{{Set}}}""", (await ReadAsync(client)).Overrides);
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.WrongState, () => TrySetAsync(client, [], new SettingPassword("password", Second)));
        Assert.IsTrue(DiskHas("7c1e", "secrets"));
        await ChangeAsync(machine, client, Reset("password"));
        Assert.AreEqual((2, """{"zone":"Rome"}"""), machine.ReadFile());
        Assert.IsFalse(DiskHas("7c1e"));
    }

    [TestMethod]
    public async Task AFileThatCanBeReadAgain_CountsAtTheNextStart()
    {
        await using (SettingsMachine before = Create())
        {
            await before.StartAsync();
            await SetAsync(before, before.OpenEditor(), "password", First);
        }
        File.Move(SecretsFile, SecretsFile + ".away");
        await using SettingsMachine machine = Create();
        Assert.AreEqual($$"""{"password":{{Lost}}}""", await machine.StartAsync());
        await machine.StopAsync();
        File.Move(SecretsFile + ".away", SecretsFile);
        await machine.StartAsync();
        Assert.AreEqual(First, (string?)Started(machine)["password"]);
        Assert.AreEqual($$"""{"password":{{Set}}}""", (await machine.ReadAsync()).Overrides);
    }

    [TestMethod]
    public async Task TheTextsCount_ForTheSpaceInTheMessage()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();

        // A quote needs seven bytes in the message, so each password needs 441 there. The file with the settings has only its number.
        await SetAsync(0);
        await SetAsync(32);
        (_, SettingProblem[] problems) = await TryAsync(64);
        Assert.IsTrue(Encoding.UTF8.GetByteCount(machine.ReadFile()!.Value.Values) < 4000);
        Assert.AreEqual("With this change, the settings of sample.clock would not fit into the 49152 bytes that a service can get at its start.", string.Join('|', (IEnumerable<SettingProblem>)problems));

        async Task SetAsync(int first)
        {
            (string id, SettingProblem[] problems) = await TryAsync(first);
            Assert.IsEmpty(problems, string.Join('|', (IEnumerable<SettingProblem>)problems));
            await EndSavedAsync(machine, client, id);
        }

        Task<(string, SettingProblem[])> TryAsync(int first) => TrySetAsync(client, [.. Enumerable.Range(first, 32).Select(static i => Edit($"networks/n{i}", $$"""{"ssid":"{{i}}"}"""))],
            [.. Enumerable.Range(first, 32).Select(static i => new SettingPassword($"networks/n{i}/password", new string('"', 63)))]);
    }

    [TestMethod]
    public async Task TheSameRequestTwice_IsOneChange()
    {
        await using SettingsMachine machine = Create();
        ISettings client = machine.OpenEditor();
        await machine.StartAsync();
        var request = new PasswordsRequest(CreateId(), Clock, (await ReadAsync(client)).View, [], [new SettingPassword("password", First)]);
        Assert.IsEmpty(await client.SetPasswordsAsync(request));
        Assert.IsEmpty(await client.SetPasswordsAsync(request));
        await SettingsMachine.RefusedAsync(JsonRpcErrorCodes.InvalidParams, () => client.SetPasswordsAsync(request with { Passwords = [new SettingPassword("networks/home/password", First)] }));
        await EndSavedAsync(machine, client, request.Id);
        Assert.IsEmpty(await client.SetPasswordsAsync(request));
        Assert.HasCount(2, machine.Harness.Launcher.Processes);
        Assert.AreEqual("password", request.Passwords[0].ToString());
        Assert.DoesNotContain("7c1e", request.ToString());
    }
}
