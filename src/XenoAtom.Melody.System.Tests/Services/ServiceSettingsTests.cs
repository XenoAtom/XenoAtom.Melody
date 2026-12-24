// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.System.Tests;

/// <summary>
/// The settings of the services: which value wins, and what happens to the file with those of this machine.
/// </summary>
[TestClass]
public sealed class ServiceSettingsTests
{
    private const string Clock = "sample.clock";

    private static readonly BootPlan s_plan = CreatePlan(imageValue: null);

    private string _folder = null!;

    private string FilePath => Path.Combine(_folder, "state", "settings.json");

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task Sources_WinInTheirOrder()
    {
        ServiceSettings settings = Load(s_plan);
        Check(settings, "of the service", "default");

        settings = Load(CreatePlan("of the image"));
        Check(settings, "of the image", "image");

        Assert.IsTrue(await settings.ChangeAsync(Clock, "greeting", "of the machine", "test", CancellationToken.None));
        Check(settings, "of the machine", "machine");
        settings = Load(CreatePlan("of the image"));
        Check(settings, "of the machine", "machine");

        settings = Load(CreatePlan("of the image"), new BootSetting(Clock, "greeting", "of the command line"));
        Check(settings, "of the command line", "command-line");

        // It is saved for the next start without this command line, and the service does not have to start again.
        Assert.IsFalse(await settings.ChangeAsync(Clock, "greeting", "later", "test", CancellationToken.None));
        Check(settings, "of the command line", "command-line");
        settings = Load(CreatePlan("of the image"));
        Check(settings, "later", "machine");

        Assert.IsTrue(await settings.ChangeAsync(Clock, "greeting", null, "test", CancellationToken.None));
        Check(settings, "of the image", "image");
        Check(Load(s_plan), "of the service", "default");

        static void Check(ServiceSettings settings, string value, string source)
        {
            Assert.AreEqual(new ServiceSetting("greeting", value, source, "What it says."), settings.List(Clock)[0]);
            Assert.AreEqual(value, settings.Get(Clock)["greeting"]);
        }
    }

    [TestMethod]
    public async Task SettingWithoutValue_IsOnlyInTheList()
    {
        ServiceSettings settings = Load(s_plan);
        Assert.AreEqual(new ServiceSetting("zone", null, "default", "Where it is."), settings.List(Clock)[1]);
        Assert.IsFalse(settings.Get(Clock).ContainsKey("zone"));

        // An empty text is a value.
        Assert.IsTrue(await settings.ChangeAsync(Clock, "zone", "", "test", CancellationToken.None));
        Assert.AreEqual("", settings.Get(Clock)["zone"]);
        Assert.IsFalse(await settings.ChangeAsync(Clock, "zone", "", "test", CancellationToken.None));
    }

    [TestMethod]
    public async Task WrongNamesAndValues_ChangeNothing()
    {
        // The machine starts, whatever the command line has.
        ServiceSettings settings = Load(s_plan, new BootSetting("sample.nobody", "greeting", "x"), new BootSetting(Clock, "nothing", "x"));
        Assert.HasCount(1, settings.Get(Clock));

        Assert.AreEqual(JsonRpcErrorCodes.NotFound, Assert.ThrowsExactly<JsonRpcException>(() => settings.List("sample.nobody")).Code);
        await RefusedAsync("sample.nobody", "greeting", "x", JsonRpcErrorCodes.NotFound, "no service 'sample.nobody'");
        await RefusedAsync(Clock, "nothing", "x", JsonRpcErrorCodes.NotFound, "no setting 'nothing'. It has: greeting, zone.");
        await RefusedAsync(Clock, "nothing", null, JsonRpcErrorCodes.NotFound, "no setting 'nothing'");
        await RefusedAsync(Clock, "greeting", "two\nlines", JsonRpcErrorCodes.InvalidParams, "line break");
        await RefusedAsync(Clock, "greeting", new string('x', SettingDefinition.MaxValueLength + 1), JsonRpcErrorCodes.InvalidParams, "more than");
        Assert.IsFalse(File.Exists(FilePath));

        async Task RefusedAsync(string service, string name, string? value, int code, string message)
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => settings.ChangeAsync(service, name, value, "test", CancellationToken.None));
            Assert.AreEqual(code, exception.Code);
            Assert.Contains(message, exception.Message);
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("null")]
    [DataRow("no JSON")]
    [DataRow("""{ "format": 2, "services": { "sample.clock": { "greeting": "x" } } }""")]
    [DataRow("""{ "format": 1, "services": null }""")]
    [DataRow("""{ "format": 1, "services": { "sample.clock": null } }""")]
    [DataRow("""{ "format": 1, "services": { "sample.clock": { "greeting": null } } }""")]
    [DataRow("""{ "format": 1, "services": { "sample.clock": { "greeting": "two\nlines" } } }""")]
    public async Task FileThatCannotBeUsed_IsKeptBesideTheNewOne(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, content);
        ServiceSettings settings = Load(s_plan);
        Assert.AreEqual("default", settings.List(Clock)[0].Source);
        Assert.AreEqual(content, File.ReadAllText(FilePath));

        await settings.ChangeAsync(Clock, "greeting", "new", "test", CancellationToken.None);
        await settings.ChangeAsync(Clock, "greeting", "newer", "test", CancellationToken.None);
        Assert.AreEqual("newer", Load(s_plan).Get(Clock)["greeting"]);
        Assert.AreEqual(content, File.ReadAllText(FilePath + ".bad"));
    }

    [TestMethod]
    public async Task ValueOfAnotherVersionOfTheSystem_Stays()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, """{ "format": 1, "services": { "sample.new": { "a": "1" }, "sample.clock": { "added-later": "2" } } }""");
        ServiceSettings settings = Load(s_plan);
        Assert.HasCount(1, settings.Get(Clock));
        await settings.ChangeAsync(Clock, "greeting", "x", "test", CancellationToken.None);

        SettingsFile file = SettingsFile.Parse(File.ReadAllBytes(FilePath));
        Assert.AreEqual("1", file.Find("sample.new", "a"));
        Assert.AreEqual("2", file.Find(Clock, "added-later"));
        Assert.AreEqual("x", file.Find(Clock, "greeting"));
    }

    [TestMethod]
    public async Task ValueThatCannotBeSaved_DoesNotCount()
    {
        File.WriteAllText(Path.GetDirectoryName(FilePath)!, "This is not a folder.");
        ServiceSettings settings = Load(s_plan);
        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => settings.ChangeAsync(Clock, "greeting", "x", "test", CancellationToken.None));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, exception.Code);
        Assert.AreEqual("default", settings.List(Clock)[0].Source);

        // The next change is not blocked by the one that failed.
        File.Delete(Path.GetDirectoryName(FilePath)!);
        Assert.IsTrue(await settings.ChangeAsync(Clock, "greeting", "x", "test", CancellationToken.None));
    }

    /// <summary>Programs without the right to read the settings can read the log, such as the dashboard.</summary>
    [TestMethod]
    public async Task Log_TellsWhoHasChangedWhat_ButNotTheValue()
    {
        const string Value = "7c1e0b52", Other = "e94fa3d6";
        using var logs = new TestLog();
        ServiceSettings settings = Load(CreatePlan(Other), new BootSetting(Clock, "nothing", Value), new BootSetting(Clock, "zone", Value));
        await settings.ChangeAsync(Clock, "greeting", Value, "a.client", CancellationToken.None);
        await settings.ChangeAsync(Clock, "greeting", null, "a.client", CancellationToken.None);
        await settings.ChangeAsync(Clock, "zone", Other, "a.client", CancellationToken.None);
        JsonRpcException error = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => settings.ChangeAsync(Clock, "greeting", Value + "\n", "a.client", CancellationToken.None));
        Assert.DoesNotContain(Value, error.Message);

        string[] messages = [.. logs.Entries.Select(static entry => entry.Message)];
        Assert.HasCount(4, messages);
        Assert.StartsWith($"The kernel parameter melody.set={Clock}:nothing has no effect.", messages[0]);
        Assert.AreEqual($"a.client sets 'greeting' of {Clock}.", messages[1]);
        Assert.AreEqual($"a.client removes the value of this machine for the setting 'greeting' of {Clock}.", messages[2]);
        Assert.AreEqual($"a.client sets 'zone' of {Clock}.", messages[3]);
        Assert.DoesNotContain(Value, SystemLog.FormatRecent());
        Assert.DoesNotContain(Other, SystemLog.FormatRecent());
    }

    private ServiceSettings Load(BootPlan plan, params BootSetting[] commandLine) => ServiceSettings.Load(() => plan, commandLine, FilePath);

    private static BootPlan CreatePlan(string? imageValue)
    {
        ServiceEntry service = ManagerHarness.Service(Clock);
        service = service with
        {
            Manifest = service.Manifest with
            {
                OldSettings =
                [
                    new SettingDefinition { Name = "greeting", Description = "What it says.", Default = "of the service" },
                    new SettingDefinition { Name = "zone", Description = "Where it is." },
                ],
            },
        };
        if (imageValue is not null) service.OldSettings.Add("greeting", imageValue);
        return new BootPlan { DefaultTarget = "test", Targets = new() { ["test"] = new PlannedTarget { Services = [Clock] } }, Services = [service] };
    }
}
