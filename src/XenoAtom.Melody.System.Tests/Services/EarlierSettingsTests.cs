// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What stays of the settings that a version of Melody without groups has saved.</summary>
[TestClass]
public sealed class EarlierSettingsTests
{
    private const string Network = "melody.network", Time = "melody.time", Display = "melody.display", Update = "melody.update";
    private const string Image = """{ "servers": ["image.example.com"] }""";

    private static readonly SettingsAuthor s_author = new("test");

    private string _folder = null!;

    private string EarlierPath => Path.Combine(_folder, "state", "settings.json");

    [TestInitialize]
    public void CreateFolder()
    {
        _folder = Directory.CreateTempSubdirectory("melody-earlier-").FullName;
        Directory.CreateDirectory(Path.Combine(_folder, "state"));
    }

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task ValuesWithANewName_CountAsThoseOfTheMachine()
    {
        Write($$"""{ "{{Time}}": { "servers": "a.example.com, 10.0.0.1:1123,, http://wrong" }, "{{Network}}": { "dns": "10.0.0.53,nobody,2001:db8::53,10.0.0.54,10.0.0.55" }, "{{Display}}": { "way": "copy" }, "sample.gone": { "text": "x" } }""");
        await using Machine machine = new(this);
        Assert.AreEqual(("a.example.com,10.0.0.1:1123", "machine"), await machine.FindAsync(Time, "servers"));

        // As before, what is wrong is left out, and so is what is too much.
        Assert.AreEqual(("10.0.0.53,2001:db8::53,10.0.0.54", "machine"), await machine.FindAsync(Network, "nameServers"));
        Assert.AreEqual(("false", "machine"), await machine.FindAsync(Display, "useGpu"));
    }

    /// <summary>An empty text has replaced the value of the image too.</summary>
    [TestMethod]
    public async Task EmptyValue_StillReplacesTheOneOfTheImage()
    {
        Write($$"""{ "{{Time}}": { "servers": "" }, "{{Display}}": { "way": "" } }""");
        await using Machine machine = new(this);
        Assert.AreEqual(("", "machine"), await machine.FindAsync(Time, "servers"));
        Assert.AreEqual(("true", "machine"), await machine.FindAsync(Display, "useGpu"));
    }

    [TestMethod]
    public async Task Reset_WritesAFile_SoThatTheOldValueDoesNotComeBack()
    {
        string old = Write($$"""{ "{{Time}}": { "servers": "a.example.com" }, "{{Network}}": { "dns": "10.0.0.53" } }""");
        await using (Machine machine = new(this))
        {
            Assert.AreEqual(Time, await machine.ChangeAsync(Time, "servers", null));
            Assert.AreEqual(("image.example.com", "image"), await machine.FindAsync(Time, "servers"));
        }

        await using (Machine machine = new(this))
        {
            Assert.AreEqual(("image.example.com", "image"), await machine.FindAsync(Time, "servers"));
            Assert.AreEqual(("10.0.0.53", "machine"), await machine.FindAsync(Network, "nameServers"), "Each group has its own file.");
        }

        // The other copy of the system reads it, and an undo needs the values of before.
        Assert.AreEqual(old, File.ReadAllText(EarlierPath));
        using JsonDocument first = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_folder, "state", "settings", Time, "earlier", "main.0.json")));
        Assert.AreEqual("""{"servers":["a.example.com"]}""", JsonSerializer.Serialize(first.RootElement.GetProperty("values")));
    }

    [TestMethod]
    public async Task DamagedFileOfAGroup_DoesNotBringTheOldValueBack()
    {
        Write($$"""{ "{{Time}}": { "servers": "a.example.com" } }""");
        string folder = Directory.CreateDirectory(Path.Combine(_folder, "state", "settings", Time)).FullName;
        File.WriteAllText(Path.Combine(folder, "main.json"), "{");
        await using Machine machine = new(this);
        Assert.AreEqual(("image.example.com", "image"), await machine.FindAsync(Time, "servers"));
    }

    [TestMethod]
    public async Task ValuesWithoutANewName_AreInTheLogUntilTheGroupHasAFile()
    {
        Write($$"""{ "{{Network}}": { "gateway": "10.9.8.1", "address": "10.9.8.7/24", "dns": "10.9.8.53" }, "{{Update}}": { "strict": "1", "test-stop": "" } }""");
        string[] network =
        [
            "An earlier version of Melody has set 'address' of melody.network on this machine. It does not count any more. A fixed address now belongs to a card: set 'cards/<hardware address>/address' of melody.network.",
            "An earlier version of Melody has set 'gateway' of melody.network on this machine. It does not count any more. A fixed address now belongs to a card: set 'cards/<hardware address>/address' of melody.network.",
        ];
        string[] update =
        [
            "An earlier version of Melody has set 'strict' of melody.update on this machine. It does not count any more. Start the machine with melody.strict=1 instead.",
            "An earlier version of Melody has set 'test-stop' of melody.update on this machine. It does not count any more.",
        ];
        await using (Machine machine = new(this))
        {
            Assert.AreSequenceEqual([.. network, .. update], await machine.GetWarningsAsync(Network));
            Assert.IsEmpty(await machine.GetWarningsAsync(Network), "Once for a start of the machine.");
            await machine.ChangeAsync(Network, "nameServers", null);
        }

        await using (Machine machine = new(this))
        {
            Assert.AreSequenceEqual(update, await machine.GetWarningsAsync(Network), "This service has no settings any more.");
        }
    }

    [TestMethod]
    [DataRow("""{ "format": 2, "services": {} }""", "has another content than they have")]
    [DataRow("""{ "format": 1, "services": { "melody.time": null } }""", "has another content than they have")]
    [DataRow("""{ "format": 1, "services": { "melody.time": { "servers": null } } }""", "has another content than they have")]
    [DataRow("""{ "format": 1, "services": { "melody.time": { "servers": 7c1e0b52 } } }""", "it is no JSON")]
    [DataRow("null", "has another content than they have")]
    public async Task FileThatCannotBeUsed_IsOnlyAMessage(string content, string message)
    {
        File.WriteAllText(EarlierPath, content);
        await using Machine machine = new(this);
        string warning = Assert.ContainsSingle(await machine.GetWarningsAsync(Time));
        Assert.Contains(message, warning);
        Assert.DoesNotContain("7c1e", warning);
        Assert.AreEqual(("image.example.com", "image"), await machine.FindAsync(Time, "servers"));
    }

    [TestMethod]
    public async Task AServiceOfAnotherOwner_DoesNotInheritAnEarlierSetting()
    {
        Write($$"""{ "{{Time}}": { "servers": "earlier.example.com", "zone": "UTC" } }""");
        await using Machine machine = new(this, "nuget.org/Another");
        Assert.AreEqual("An earlier version of Melody has set 'zone' of melody.time on this machine. It does not count any more.", Assert.ContainsSingle(await machine.GetWarningsAsync(Time)));
        Assert.AreEqual(("image.example.com", "image"), await machine.FindAsync(Time, "servers"));
    }

    [TestMethod]
    public async Task AnOversizedEarlierFile_DoesNotCount()
    {
        string content = Write($$"""{ "{{Time}}": { "servers": "earlier.example.com" } }""");
        File.WriteAllText(EarlierPath, content.PadRight(SettingsStore.MaxLength + 1));
        await using Machine machine = new(this);
        Assert.AreEqual(("image.example.com", "image"), await machine.FindAsync(Time, "servers"));
    }

    private string Write(string services)
    {
        string content = $$"""{ "format": 1, "services": {{services}} }""";
        File.WriteAllText(EarlierPath, content);
        return content;
    }

    /// <summary>A machine with the services that had settings, whose files are in the folder of the test.</summary>
    private sealed class Machine : IAsyncDisposable
    {
        private readonly ManagerHarness _harness;
        private readonly SettingsManager _settings;

        internal Machine(EarlierSettingsTests test, string owner = ServiceRule.ImageSigner)
        {
            _harness = new ManagerHarness(
                Create(Network, """ "nameServers": { "description": "The name servers.", "type": "array", "items": { "type": "string", "x-format": "IPAddress" }, "maxItems": 3, "default": [] } """),
                Create(Time, """ "servers": { "description": "The servers.", "type": "array", "items": { "type": "string", "x-format": "HostAndPort" }, "maxItems": 8, "default": [] } """, Image),
                Create(Display, """ "useGpu": { "description": "Whether it uses the GPU.", "type": "boolean", "default": true } """, """{ "useGpu": false }"""),
                ManagerHarness.Service(Update));
            string root = Path.Combine(test._folder, "state", "settings");
            _settings = new SettingsManager(_harness.Manager, new ChangeGate(_harness.Manager.Loop), _ => new SettingsOwner(owner, IsTemporary: false), [], new SettingsStore(root, TimeProvider.System), test.EarlierPath, _harness.Time);
            _harness.Manager.GetSettings = _settings.GetForStartAsync;

            static ServiceEntry Create(string id, string members, string image = "{}")
            {
                ServiceEntry service = ManagerHarness.Service(id);
                return service with
                {
                    Manifest = service.Manifest with { Settings = new(StringComparer.Ordinal) { [id] = TestSettings.Json(TestSettings.Schema(id, members)) } },
                    Settings = new(StringComparer.Ordinal) { [id] = TestSettings.Json(image) },
                };
            }
        }

        internal async Task<(string? Value, string Source)> FindAsync(string group, string path)
        {
            ServiceSetting setting = (await RunAsync(settings => settings.ListSettingsAsync(group))).Single(setting => setting.Name == path);
            Assert.IsNull(setting.Problem);
            return (setting.Value, setting.Source);
        }

        internal Task<string?> ChangeAsync(string group, string path, string? text) => RunAsync(settings => settings.ChangeSettingAsync(group, path, text, s_author, CancellationToken.None));

        /// <summary>Gets what the log says when the settings of a service are read for its start.</summary>
        internal async Task<string[]> GetWarningsAsync(string service)
        {
            using var logs = new TestLog();
            await await _harness.RunAsync(manager => manager.StartAsync(service, "test")).WaitAsync(ManagerHarness.Timeout);
            await await _harness.RunAsync(manager => manager.StopAsync(service)).WaitAsync(ManagerHarness.Timeout);
            return [.. logs.Entries.Select(static entry => entry.Message).Where(static message => message.Contains("earlier version"))];
        }

        private async Task<T> RunAsync<T>(Func<SettingsManager, Task<T>> action) => await await _harness.RunAsync(_ => action(_settings)).WaitAsync(ManagerHarness.Timeout);

        public ValueTask DisposeAsync() => _harness.DisposeAsync();
    }
}
