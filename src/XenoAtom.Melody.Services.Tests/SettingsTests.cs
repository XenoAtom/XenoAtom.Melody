// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.JsonRpc.Generated;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>What an author writes for a group of settings, and what the build makes of it.</summary>
[TestClass]
public sealed class SettingsTests
{
    [TestMethod]
    public void Record_HasASchemaThatSystemCanRead()
    {
        SettingsSchema schema = ReadSchema("sample.probe.cards");

        Assert.AreEqual("sample.probe.cards", schema.Name);
        Assert.AreEqual("How the probe reaches its networks.", schema.Description);
        Assert.AreEqual(SettingRisk.LosesConnection, schema.Risk);
        CollectionAssert.AreEqual(new[] { "nameServers", "cards", "zone", "way", "tries" }, schema.Root.Members.Select(static member => member.Name).ToArray());

        SettingNode servers = schema.Root.Find("nameServers")!.Type;
        Assert.AreEqual((SettingShape.List, 3), (servers.Shape, servers.MaxCount));
        Assert.AreEqual((SettingShape.Text, TextFormat.IPAddress), (servers.Element!.Shape, servers.Element.Format));

        SettingNode cards = schema.Root.Find("cards")!.Type;
        Assert.AreEqual((SettingShape.Dictionary, 8, TextFormat.HardwareAddress), (cards.Shape, cards.MaxCount, cards.KeyFormat));
        Assert.IsTrue(cards.Element!.Find("address")!.IsRequired);
        Assert.AreEqual(TextFormat.IPv4Prefix, cards.Element.Find("address")!.Type.Format);

        SettingNode zone = schema.Root.Find("zone")!.Type;
        Assert.AreEqual((SettingShape.Text, TextFormat.TimeZone, true), (zone.Shape, zone.Format, zone.CanBeNull));
        CollectionAssert.AreEqual(new[] { new SettingChoice("Copy", "Through memory."), new SettingChoice("Direct", "Without a copy.") }, schema.Root.Find("way")!.Type.Choices);
        Assert.AreEqual((1, 9), (schema.Root.Find("tries")!.Type.Minimum!.Value.GetInt32(), schema.Root.Find("tries")!.Type.Maximum!.Value.GetInt32()));
        Assert.AreEqual(3, schema.Root.Find("tries")!.Default!.Value.GetInt32());
    }

    [TestMethod]
    public void Risk_IsAlsoThereWhenNothingCanBreak() => Assert.AreEqual(SettingRisk.None, ReadSchema("sample.probe").Risk);

    [TestMethod]
    [DataRow(TextFormat.IPAddress)]
    [DataRow(TextFormat.HostAndPort)]
    public void Attributes_HaveWhatTheyWereGiven(TextFormat format)
    {
        Assert.AreEqual(format, new TextFormatAttribute(format).Format);
        Assert.AreEqual(format, new KeyFormatAttribute(format).Format);
        var settings = new MelodySettingsAttribute("sample.probe", SettingRisk.LosesScreen);
        Assert.AreEqual(("sample.probe", SettingRisk.LosesScreen), (settings.Name, settings.Risk));
    }

    [TestMethod]
    public void Problems_KeepTheirPlace()
    {
        var problems = new SettingProblems();
        problems.Add("The group is wrong.");
        problems.Add("This is not a usable router.", "cards", "a/b~c", "gateway");

        Assert.AreEqual(2, problems.Count);
        CollectionAssert.AreEqual(new[] { new SettingProblem(string.Empty, "The group is wrong."), new SettingProblem("cards/a~1b~0c/gateway", "This is not a usable router.") }, problems.ToArray());
    }

    [TestMethod]
    public void Problems_RefuseWhatCannotBeAPath()
    {
        var problems = new SettingProblems();

        Assert.ThrowsExactly<ArgumentException>(() => problems.Add("Wrong.", "cards", string.Empty));
        Assert.ThrowsExactly<ArgumentException>(() => problems.Add("Wrong.", "a=b"));
        Assert.ThrowsExactly<ArgumentException>(() => problems.Add("Wrong.", "cards", null!));
        Assert.ThrowsExactly<ArgumentException>(() => problems.Add("Wrong.", "a", "b", "c", "d", "e", "f"));
        Assert.ThrowsExactly<ArgumentException>(() => problems.Add(" "));
        Assert.AreEqual(0, problems.Count);
    }

    [TestMethod]
    public void Problems_FitIntoOneMessage()
    {
        var problems = new SettingProblems();
        for (int i = 0; i < 2 * SettingProblems.MaxCount; i++) problems.Add(new string('\u4e00', 1000), [.. Enumerable.Repeat(new string('\u4e00', SettingPath.MaxNameLength), 5)]);

        SettingProblem[] kept = problems.ToArray();
        Assert.HasCount(SettingProblems.MaxCount, kept);
        Assert.IsTrue(Array.TrueForAll(kept, static problem => problem.Text.Length == SettingProblems.MaxTextLength));

        // A message has at most 64 KiB, and the serializer writes each of these characters as an escape of six.
        string json = JsonSerializer.Serialize(kept, SettingsTestsJson.Default.SettingProblemArray);
        Assert.Contains("\\u4E00", json);
        Assert.IsLessThan(60 * 1024, json.Length);
    }

    [TestMethod]
    public void ProblemText_IsOneLineThatCanBeWritten()
    {
        var problems = new SettingProblems();
        problems.Add("One\nline\t\u001b[31m");
        problems.Add("\ud83d\ude00 \ud83d \ude00");
        problems.Add(new string('a', SettingProblems.MaxTextLength - 1) + "\ud83d\ude00");

        string[] texts = [.. problems.ToArray().Select(static problem => problem.Text)];
        Assert.AreEqual("One line  [31m", texts[0]);
        Assert.AreEqual("\ud83d\ude00 ? ?", texts[1]);
        Assert.AreEqual(new string('a', SettingProblems.MaxTextLength - 1) + "?", texts[2]);
    }

    [TestMethod]
    public async Task Service_GetsTheDefaults()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ProbeService>();
        Assert.AreEqual("Hello, servers: , cards: , zone: none, way: Copy, tries: 3", await machine.Open<INames>().GetAsync(default));
    }

    [TestMethod]
    public async Task Service_GetsTheSettingsInTheirUsualSpelling()
    {
        var cards = new ProbeCards { NameServers = ["FD00::1"], Cards = new() { ["52-54-00-AB-CD-EF"] = new ProbeCard { Address = " 10.0.0.5/24" } }, Zone = "Europe/Paris", Way = ProbeWay.Direct, Tries = 9 };
        await using TestMachine machine = await TestMachine.StartAsync<ProbeService>(new TestMachineOptions { Settings = [cards] });
        const string Expected = "Hello, servers: fd00::1, cards: 52:54:00:ab:cd:ef 10.0.0.5/24, zone: Europe/Paris, way: Direct, tries: 9";
        Assert.AreEqual(Expected, await machine.Open<INames>().GetAsync(default));

        await machine.RestartAsync();
        Assert.AreEqual(Expected, await machine.Open<INames>().GetAsync(default));
    }

    [TestMethod]
    public async Task ServiceThatTheTestCreates_CanAskForItsSettings()
    {
        ProbeSettings? settings = null;
        await using TestMachine machine = await TestMachine.StartAsync(new TestMachineOptions { Settings = [new ProbeSettings { Greeting = "Hi" }] }, context =>
        {
            settings = context.GetSettings<ProbeSettings>();
            Assert.Contains("does not get the settings ProbeCard. Add them to the parameters", Assert.ThrowsExactly<InvalidOperationException>(() => context.GetSettings<ProbeCard>()).Message);
            return new ProbeService(context.GetSettings<ProbeCards>(), settings);
        });
        Assert.AreEqual("Hi", settings?.Greeting);
    }

    [TestMethod]
    public async Task SettingsThatAMachineRefuses_AreAnError()
    {
        await AssertRefusedAsync("A machine does not accept the settings ProbeCards: tries: This must be a whole number from 1 to 9.", new ProbeCards { Tries = 10 });
        await AssertRefusedAsync("A machine does not accept the settings ProbeCards: nameServers: This can have at most 3 values.", new ProbeCards { NameServers = ["10.0.0.1", "10.0.0.2", "10.0.0.3", "10.0.0.4"] });
        await AssertRefusedAsync("The settings ProbeSettings are there twice.", new ProbeSettings(), new ProbeSettings());
        await AssertRefusedAsync("A group of settings cannot be null.", null!, new ProbeSettings());
        await AssertRefusedAsync("The service 'sample.probe' does not get the settings ProbeCard. It has: ProbeCards, ProbeSettings.", new ProbeCard { Address = "10.0.0.5/24" });
        ArgumentException exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => TestMachine.StartAsync<CounterService>(new TestMachineOptions { Provide = [new FakeStore()], Settings = [new ProbeSettings()] }));
        Assert.Contains("The service 'test.counter' does not get the settings ProbeSettings. It has none.", exception.Message);
    }

    [TestMethod]
    public async Task SuppliedValues_DoNotHideAnInvalidDefault()
    {
        var options = new TestMachineOptions { Settings = [new UnusableDefaults { Name = "clock" }] };
        ArgumentException error = await Assert.ThrowsExactlyAsync<ArgumentException>(async () =>
        {
            await using TestMachine machine = await TestMachine.StartAsync<NeedsNameService>(options);
        });
        Assert.Contains("The service 'sample.name' does not accept the defaults of UnusableDefaults: name: A name is required.", error.Message);
    }

    [TestMethod]
    public async Task SettingsThatTheServiceRefuses_AreAnErrorBeforeItsStart()
    {
        ProbeService.Created = 0;
        var cards = new ProbeCards { NameServers = ["10.0.0.1"], Cards = new() { ["52:54:00:12:34:56"] = new ProbeCard { Address = "10.0.0.1/24" } } };
        await AssertRefusedAsync("The service 'sample.probe' does not accept the settings ProbeCards: cards/52:54:00:12:34:56/address: A card cannot be its own name server.", cards);
        Assert.AreEqual(0, ProbeService.Created);
    }

    [TestMethod]
    public async Task CheckThatThrows_RefusesTheGroupAndLogsNoValue()
    {
        var output = new List<string>();
        var options = new TestMachineOptions { Settings = [new ProbeSettings { Greeting = "secret" }], Output = line => { lock (output) output.Add(line); } };
        ArgumentException exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => TestMachine.StartAsync<ProbeService>(options));

        Assert.Contains("The service cannot check these values: its code failed with FormatException. The log has more.", exception.Message);
        string log;
        lock (output) log = string.Join('\n', output);
        Assert.Contains("The check of the settings 'sample.probe' failed with System.FormatException.", log);
        Assert.Contains(nameof(ProbeSettings.Check), log);
        Assert.DoesNotContain("secret", log);
    }

    [TestMethod]
    public async Task ProcessAnswersForItsGroups_AlsoAfterTheStart()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ProbeService>();
        IMelodyProcess process = machine.Process;

        Assert.IsEmpty(await process.CheckSettingsAsync("sample.probe.cards", "{}", default));
        CollectionAssert.AreEqual(new[] { new SettingProblem("nameServers", "One server is there twice.") }, await process.CheckSettingsAsync("sample.probe.cards", """{"nameServers":["10.0.0.1","10.0.0.1"]}""", default));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => process.CheckSettingsAsync("sample.probe.other", "{}", default))).Code);

        // What does not fit the record is a mistake of System. Nobody gets the message of the reader, which has the key.
        SettingProblem problem = Assert.ContainsSingle(await process.CheckSettingsAsync("sample.probe.cards", """{"cards":{"secret":5}}""", default));
        Assert.AreEqual(new SettingProblem(string.Empty, "The service cannot check these values: its code failed with InvalidOperationException. The log has more."), problem);
        Assert.AreEqual("Hello, servers: , cards: , zone: none, way: Copy, tries: 3", await machine.Open<INames>().GetAsync(default));
    }

    [TestMethod]
    public void ReplacedSettings_AreInTheSchema()
    {
        SettingMember[] members = ReadSchema("sample.times").Root.Members;
        Assert.AreEqual("servers>sources fallback>sources name>label sources label", string.Join(' ', members.Select(static member => member.ReplacedBy is { } name ? $"{member.Name}>{name}" : member.Name)));
    }

    [TestMethod]
    [DataRow("""{"servers":["b:1","a:2"]}""", "sources", """{"b:1":{"order":1},"a:2":{"order":2}}""", DisplayName = "A list becomes a dictionary")]
    [DataRow("""{"servers":["a:1"],"fallback":"b:2"}""", "sources", """{"a:1":{"order":1},"b:2":{"order":9}}""", DisplayName = "Two settings become one")]
    [DataRow("""{"fallback":null}""", "sources", "{}", DisplayName = "An empty value has a result too")]
    [DataRow("""{"name":"Clock"}""", "label", "\"Clock\"", DisplayName = "Another name")]
    public async Task Process_ConvertsOldSettings(string old, string name, string expected)
    {
        await using TestMachine machine = await TestMachine.StartAsync<TimesService>();
        using JsonDocument answer = JsonDocument.Parse(await machine.Process.ReplaceSettingsAsync("sample.times", old, default));
        Assert.AreEqual(expected, answer.RootElement.GetProperty(name).GetRawText());

        // They would only make the message larger.
        using JsonDocument values = JsonDocument.Parse(old);
        foreach (JsonProperty property in values.RootElement.EnumerateObject()) Assert.IsFalse(answer.RootElement.TryGetProperty(property.Name, out _), property.Name);
    }

    [TestMethod]
    [DataRow("throw", "FormatException")]
    [DataRow("nothing", "InvalidOperationException")]
    public async Task ConversionThatFails_LogsNoValue(string name, string type)
    {
        var output = new List<string>();
        await using TestMachine machine = await TestMachine.StartAsync<TimesService>(new TestMachineOptions { Output = line => { lock (output) output.Add(line); } });
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Process.ReplaceSettingsAsync("sample.times", $$"""{"name":"{{name}}"}""", default));
        Assert.AreEqual((JsonRpcErrorCodes.InternalError, $"The service cannot convert this value: its code failed with {type}. The log has more."), (exception.Code, exception.Message));

        string log;
        lock (output) log = string.Join('\n', output);
        Assert.Contains($"The conversion of the settings 'sample.times' failed with System.{type}.", log);
        Assert.DoesNotContain("The secret", log);
        Assert.AreEqual("new", await machine.Open<INames>().GetAsync(default));
    }

    [TestMethod]
    public async Task GroupWithoutReplacedSettings_ConvertsNothing()
    {
        await using TestMachine machine = await TestMachine.StartAsync<ProbeService>();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Process.ReplaceSettingsAsync("sample.probe", "{}", default));
        Assert.AreEqual((JsonRpcErrorCodes.NotFound, "The settings 'sample.probe' have none that is replaced."), (exception.Code, exception.Message));
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Process.ReplaceSettingsAsync("sample.probe.other", "{}", default))).Code);
    }

    /// <summary>A test gives the old settings to the service as a machine has them after an update.</summary>
    [TestMethod]
    public async Task OldSettingsOfATest_AreConverted()
    {
        await AssertAsync("new a:1=1 b:2=9", new TimesSettings { Servers = ["a:1"], Fallback = "b:2" });
        await AssertAsync("Clock", new TimesSettings { Name = "Clock" });

        // The newer setting counts, as on a machine that has both.
        await AssertAsync("Label c:3=3", new TimesSettings { Servers = ["a:1"], Name = "Clock", Label = "Label", Sources = new() { ["c:3"] = new TimesSource { Order = 3 } } });

        static async Task AssertAsync(string expected, TimesSettings settings)
        {
            await using TestMachine machine = await TestMachine.StartAsync<TimesService>(new TestMachineOptions { Settings = [settings] });
            Assert.AreEqual(expected, await machine.Open<INames>().GetAsync(default));

            // The next process converts them again.
            await machine.RestartAsync();
            Assert.AreEqual(expected, await machine.Open<INames>().GetAsync(default));
        }
    }

    [TestMethod]
    [DataRow("throw", "The service 'sample.times' cannot convert 'name' of TimesSettings to 'label'. The service cannot convert this value: its code failed with FormatException. The log has more.")]
    [DataRow("a label with more than 20 characters", "The service 'sample.times' cannot convert 'name' of TimesSettings to 'label'. The service has converted this to something that 'label' cannot have. This must have at most 20 characters.")]
    public async Task OldSettingsOfATest_ThatCannotBeConverted_StopIt(string name, string expected)
    {
        ArgumentException exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => TestMachine.StartAsync<TimesService>(new TestMachineOptions { Settings = [new TimesSettings { Name = name }] }));
        Assert.StartsWith(expected, exception.Message);
    }

    [TestMethod]
    public async Task SettingsOnTrial_AreSavedLater()
    {
        var saved = new List<Task>();
        var options = new TestMachineOptions { IsTrial = true };
        await using TestMachine machine = await TestMachine.StartAsync<ProbeService>(options, context =>
        {
            saved.Add(context.SettingsSaved);
            return new ProbeService(context.GetSettings<ProbeCards>(), context.GetSettings<ProbeSettings>());
        });
        Assert.IsFalse(saved[0].IsCompleted);
        await machine.SaveSettingsAsync();
        await saved[0].WaitAsync(TimeSpan.FromSeconds(10));

        // Each later process has settings that are saved, whether these or the ones from before.
        await machine.RestartAsync();
        Assert.IsTrue(saved[1].IsCompletedSuccessfully);
        await machine.StopAsync();
        InvalidOperationException exception = await Assert.ThrowsExactlyAsync<InvalidOperationException>(machine.SaveSettingsAsync);
        Assert.AreEqual("The service 'sample.probe' has stopped, so its settings cannot be saved.", exception.Message);
    }

    [TestMethod]
    public async Task App_HasNoSettings()
    {
        await using TestMachine machine = await TestMachine.StartAsync();
        await machine.ConnectAppAsync();
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Apps.Single().Contract.CheckSettingsAsync("test.app", "{}", default));
        Assert.AreEqual((JsonRpcErrorCodes.NotFound, "The app 'test.app' has no settings."), (exception.Code, exception.Message));
        exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Apps.Single().Contract.ReplaceSettingsAsync("test.app", "{}", default));
        Assert.AreEqual((JsonRpcErrorCodes.NotFound, "The app 'test.app' has no settings."), (exception.Code, exception.Message));
        exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => machine.Apps.Single().Contract.UseSettingsAsync("test.app", "{}", default));
        Assert.AreEqual((JsonRpcErrorCodes.NotFound, "The app 'test.app' has no settings."), (exception.Code, exception.Message));
    }

    private static async Task AssertRefusedAsync(string message, params object[] groups)
    {
        ArgumentException exception = await Assert.ThrowsExactlyAsync<ArgumentException>(() => TestMachine.StartAsync<ProbeService>(new TestMachineOptions { Settings = groups }));
        Assert.Contains(message, exception.Message);
    }

    /// <summary>Reads what the source generator has written for a record of this project.</summary>
    private static SettingsSchema ReadSchema(string name)
    {
        JsonRpcGeneratedFileAttribute file = typeof(SettingsTests).Assembly.GetCustomAttributes<JsonRpcGeneratedFileAttribute>().Single(file => file.Path == $"{name}.schema.json");
        using JsonDocument document = JsonDocument.Parse(file.Content);
        return SettingsSchema.Parse(document.RootElement);
    }
}

/// <summary>How the probe reaches its networks.</summary>
[MelodySettings("sample.probe.cards", SettingRisk.LosesConnection, Json = typeof(SettingsTestsJson))]
internal sealed record ProbeCards : ICheckSettings
{
    /// <summary>The name servers.</summary>
    [MaxCount(3), TextFormat(TextFormat.IPAddress)]
    public string[] NameServers { get; init; } = [];

    /// <summary>The cards by their hardware address.</summary>
    [MaxCount(8), KeyFormat(TextFormat.HardwareAddress)]
    public Dictionary<string, ProbeCard> Cards { get; init; } = [];

    /// <summary>The time zone, or none.</summary>
    [TextFormat(TextFormat.TimeZone)]
    public string? Zone { get; init; }

    /// <summary>How the frames travel.</summary>
    public ProbeWay Way { get; init; }

    /// <summary>How often the probe tries.</summary>
    [Range(1, 9)]
    public int Tries { get; init; } = 3;

    public void Check(SettingProblems problems)
    {
        if (NameServers.Distinct().Count() < NameServers.Length) problems.Add("One server is there twice.", "nameServers");
        foreach ((string key, ProbeCard card) in Cards)
        {
            if (NameServers.Contains(card.Address.Split('/')[0])) problems.Add("A card cannot be its own name server.", "cards", key, "address");
        }
    }
}

/// <summary>The fixed address of a card.</summary>
internal sealed record ProbeCard
{
    /// <summary>The address.</summary>
    [TextFormat(TextFormat.IPv4Prefix)]
    public required string Address { get; init; }
}

internal enum ProbeWay
{
    /// <summary>Through memory.</summary>
    Copy,

    /// <summary>Without a copy.</summary>
    Direct,
}

/// <summary>What the probe says.</summary>
[MelodySettings("sample.probe", SettingRisk.None, Json = typeof(SettingsTestsJson))]
internal sealed record ProbeSettings : ICheckSettings
{
    /// <summary>The greeting.</summary>
    [StringLength(20)]
    public string Greeting { get; init; } = "Hello";

    public void Check(SettingProblems problems)
    {
        if (Greeting == "secret") throw new FormatException($"'{Greeting}' is wrong.");
    }
}

/// <summary>A service that tells its settings.</summary>
[MelodyService("sample.probe")]
internal sealed class ProbeService : INames
{
    private readonly ProbeCards _cards;
    private readonly ProbeSettings _settings;

    public ProbeService(ProbeCards cards, ProbeSettings settings)
    {
        (_cards, _settings) = (cards, settings);
        Created++;
    }

    /// <summary>Gets or sets how many of them there were.</summary>
    internal static int Created { get; set; }

    public Task<string> GetAsync(CancellationToken cancellationToken) =>
        Task.FromResult($"{_settings.Greeting}, servers: {string.Join(' ', _cards.NameServers)}, cards: {string.Join(' ', _cards.Cards.Select(static card => $"{card.Key} {card.Value.Address}"))}, zone: {_cards.Zone ?? "none"}, way: {_cards.Way}, tries: {_cards.Tries}");
}

/// <summary>A group whose default the service cannot use.</summary>
[MelodySettings("sample.name", SettingRisk.None, Json = typeof(SettingsTestsJson))]
internal sealed record UnusableDefaults : ICheckSettings
{
    /// <summary>The name to return.</summary>
    public string Name { get; init; } = "";

    public void Check(SettingProblems problems)
    {
        if (Name.Length == 0) problems.Add("A name is required.", "name");
    }
}

[MelodyService("sample.name")]
internal sealed class NeedsNameService(UnusableDefaults settings) : INames
{
    public Task<string> GetAsync(CancellationToken cancellationToken) => Task.FromResult(settings.Name);
}

/// <summary>Where the time comes from, with settings of an earlier version.</summary>
[MelodySettings("sample.times", SettingRisk.None, Json = typeof(SettingsTestsJson))]
internal sealed record TimesSettings : IReplaceSettings<TimesSettings>
{
    /// <summary>The servers. The sources replace them.</summary>
    [ReplacedBy(nameof(Sources)), MaxCount(8)]
    public string[] Servers { get; init; } = [];

    /// <summary>The last server. The sources replace it.</summary>
    [ReplacedBy(nameof(Sources))]
    public string? Fallback { get; init; }

    /// <summary>The name. The label replaces it.</summary>
    [ReplacedBy(nameof(Label))]
    public string Name { get; init; } = "";

    /// <summary>The sources by their address.</summary>
    [MaxCount(9)]
    public Dictionary<string, TimesSource> Sources { get; init; } = [];

    /// <summary>What the service answers.</summary>
    [StringLength(20)]
    public string Label { get; init; } = "new";

    public static TimesSettings Replace(TimesSettings old)
    {
        if (old.Name == "throw") throw new FormatException($"The secret '{old.Name}' is wrong.");
        if (old.Name == "nothing") return null!;
        Dictionary<string, TimesSource> sources = [];
        for (int i = 0; i < old.Servers.Length; i++) sources[old.Servers[i]] = new TimesSource { Order = i + 1 };
        if (old.Fallback is { } fallback) sources[fallback] = new TimesSource { Order = 9 };
        return old with { Sources = sources, Label = old.Name };
    }
}

/// <summary>A source of the time.</summary>
internal sealed record TimesSource
{
    /// <summary>When it is asked.</summary>
    public required int Order { get; init; }
}

/// <summary>A service that tells its label and its sources.</summary>
[MelodyService("sample.times")]
internal sealed class TimesService(TimesSettings settings) : INames
{
    public Task<string> GetAsync(CancellationToken cancellationToken) => Task.FromResult(string.Join(' ', [settings.Label, .. settings.Sources.Select(static source => $"{source.Key}={source.Value.Order}")]));
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(TimesSettings))]
[JsonSerializable(typeof(UnusableDefaults))]
[JsonSerializable(typeof(ProbeCards))]
[JsonSerializable(typeof(ProbeSettings))]
[JsonSerializable(typeof(SettingProblem[]))]
internal sealed partial class SettingsTestsJson : JsonSerializerContext;
