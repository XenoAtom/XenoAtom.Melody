// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.Json.Nodes;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;
using static XenoAtom.Melody.System.Tests.SettingsMachine;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The way of the settings from a stick to the disk that <c>melody setup</c> has written: out of one machine, over the first partition, and into the files of another one. All of them are folders here.</summary>
[TestClass]
public sealed class SettingsTransferTests
{
    private const string Machine = MachineService.Group;
    private const string ClockValues = """{"zone":"CET","cards":{"a":null},"password":{"$secret":14},"networks":{"home":{"ssid":"Home","password":{"$secret":9}}}}""", DisplayValues = """{"place":"Lab"}""", MachineValues = """{"name":"lab-1"}""";

    // The disk gives the passwords its own numbers.
    private const string SavedClock = """{"zone":"CET","cards":{"a":null},"password":{"$secret":true},"networks":{"home":{"ssid":"Home","password":{"$secret":true}}}}""";

    // Nothing else has these texts, so a search finds each copy.
    private const string Password = "first-7c1e \"é\\", InEntry = "second-93ab";

    private readonly string _root = Directory.CreateTempSubdirectory("melody-transfer-").FullName;

    // The groups of the image: two of a service, and the one of System.
    private readonly BootPlan _image = CreateImage(TestSettings.Zone, TestSettings.Cards, TestSettings.Password, TestSettings.Networks);

    private string Stick => Path.Combine(_root, "stick");

    private string Disk => Path.Combine(_root, "disk");

    private string OnPartition => Path.Combine(_root, "esp", SystemDiskLayout.SettingsFile);

    private string PasswordsOnPartition => Path.Combine(_root, "esp", SystemDiskLayout.SecretsFile);

    [TestInitialize]
    public void Create()
    {
        foreach (string folder in (string[])[Stick, Disk, Path.GetDirectoryName(OnPartition)!]) Directory.CreateDirectory(folder);
    }

    [TestCleanup]
    public void Delete() => Directory.Delete(_root, recursive: true);

    private static BootPlan CreateImage(params string[] members)
    {
        ServiceEntry service = ManagerHarness.Service(Clock);
        service = service with
        {
            Manifest = service.Manifest with
            {
                Settings = new(StringComparer.Ordinal)
                {
                    [Clock] = TestSettings.Json(TestSettings.Schema(Clock, string.Join(", ", members))),
                    [Display] = TestSettings.Json(TestSettings.Schema(Display, TestSettings.Place)),
                },
            },
        };
        return new BootPlan { IsDevelopment = false, DefaultTarget = "test", Targets = new() { ["test"] = new PlannedTarget { Services = [Clock], Required = [] } }, Services = [service] };
    }

    private SettingsStore OpenDisk(Action<SettingsSaveStep>? onStep = null) => new(Path.Combine(Disk, "state", "settings"), TimeProvider.System, onStep);

    /// <summary>Starts the new disk, as far as the settings go.</summary>
    private void Start(Action<SettingsSaveStep>? onStep = null)
    {
        using var esp = new EspVolume(Path.Combine(_root, "esp"));
        SettingsTransfer.Import(esp, OpenDisk(onStep), _image);
    }

    /// <summary>Writes the files as an installer. The numbers of the passwords are those of the other machine, which has used more of them.</summary>
    private void Transfer(params (string Group, string Values)[] groups)
    {
        File.WriteAllBytes(OnPartition, SettingsFile.Write(groups.ToDictionary(static group => group.Group, static group => JsonNode.Parse(group.Values)!.AsObject())));
        File.WriteAllBytes(PasswordsOnPartition, TransferredSecrets.Write(new()
        {
            [Clock] = new() { [14] = new NewSecret("password", """{"zone":"CET"}""", Password), [9] = new NewSecret("networks/home/password", """{"isOpen":false,"ssid":"Home"}""", InEntry) },
        }));
    }

    private void TransferAll() => Transfer((Clock, ClockValues), (Display, DisplayValues), (Machine, MachineValues));

    /// <summary>Checks that the disk has both passwords of the clock, under the numbers that the group names, and no other one.</summary>
    private void AssertPasswords(string password = Password, string inEntry = InEntry)
    {
        SettingsStore store = OpenDisk();
        store.CollectSecrets(Clock, Clock);
        var texts = new Dictionary<int, string>();
        StoredSecrets secrets = store.LoadSecrets(Clock, Clock, ServiceRule.ImageSigner, texts);
        Assert.IsNull(secrets.Problem);
        JsonObject values = store.Load(Clock, Clock, ServiceRule.ImageSigner).Current!.Values;
        int first = SecretReference.GetNumber(values["password"]), second = SecretReference.GetNumber(values["networks"]!["home"]!["password"]);
        CollectionAssert.AreEquivalent(new[] { first, second }, texts.Keys);
        Assert.AreEqual(("password", password), (secrets.Find(first)!.Path, texts[first]));
        Assert.AreEqual(("networks/home/password", inEntry), (secrets.Find(second)!.Path, texts[second]));
    }

    private (int Revision, string Values)? Read(string group)
    {
        StoredSettings stored = OpenDisk().Load(group == Display ? Clock : group, group, ServiceRule.ImageSigner);
        Assert.IsNull(stored.Problem);
        return stored.Current is { } current ? (current.Revision, SettingsLayers.HideSecrets(current.Values)!.ToJsonString()) : null;
    }

    private void AssertAllAreThere()
    {
        Assert.AreEqual((1, SavedClock), Read(Clock));
        Assert.AreEqual((1, DisplayValues), Read(Display));
        Assert.AreEqual((1, MachineValues), Read(Machine));
        AssertPasswords();
        AssertPartitionIsClean();
    }

    private void AssertPartitionIsClean() => Assert.IsEmpty(Directory.GetFiles(Path.GetDirectoryName(OnPartition)!), "The settings are still on the partition that everybody can read.");

    private async Task<byte[]?> ExportAsync(SettingsMachine machine) => (await ExportAllAsync(machine))?.Settings;

    private static async Task<TransferredSettings?> ExportAllAsync(SettingsMachine machine) => await machine.RunAsync(settings => settings.ExportAsync(machine.Harness.Manager.Plan));

    /// <summary>The goal of all this: the machine on the disk has the settings that it had on the stick.</summary>
    [TestMethod]
    public async Task TheNewDisk_HasTheSettingsOfTheStick()
    {
        const string image = """{ "zone": "EST", "cards": { "52:54:00:12:34:56": { "address": "10.0.0.1/24" }, "52:54:00:12:34:57": { "address": "10.0.0.2/24" } } }""";
        string zones = Path.Combine(_root, "zoneinfo");
        Directory.CreateDirectory(Path.Combine(zones, "Europe"));
        foreach (string zone in (string[])["UTC", "Europe/Paris"]) File.WriteAllText(Path.Combine(zones, zone), "TZif2 and more");
        SettingsState[] before, after;
        await using (SettingsMachine stick = new(Stick, image, hasDisplay: true, system: CreateSystem()))
        {
            await StartSystemAsync(stick);
            await stick.StartAsync();
            ISettings client = stick.OpenEditor();
            await SaveAsync(stick, client, Machine, new("name", SettingEditKind.Set, "\"lab-1\""), new("timeZone", SettingEditKind.Set, "\"Europe/Paris\""));
            await SaveAsync(stick, client, Clock, new("zone", SettingEditKind.Set, "\"CET\""), new("cards/52:54:00:12:34:57", SettingEditKind.Remove));
            before = [await stick.ReadAsync(Machine), await stick.ReadAsync(Clock), await stick.ReadAsync(Display)];
            File.WriteAllBytes(OnPartition, (await ExportAsync(stick))!);
        }

        MachineService system = CreateSystem();
        await using (SettingsMachine disk = new(Disk, image, hasDisplay: true, system: system))
        {
            using (var esp = new EspVolume(Path.Combine(_root, "esp"))) SettingsTransfer.Import(esp, new SettingsStore(disk.Root, TimeProvider.System), disk.Harness.Manager.Plan);
            await StartSystemAsync(disk);
            Assert.AreEqual(new MachineState("lab-1", "Europe/Paris"), system.State);
            Assert.Contains("\"zone\":\"CET\"", await disk.StartAsync());
            after = [await disk.ReadAsync(Machine), await disk.ReadAsync(Clock), await disk.ReadAsync(Display)];
        }
        for (int i = 0; i < before.Length; i++)
        {
            Assert.AreSequenceEqual(before[i].Values, after[i].Values);
            Assert.AreEqual(before[i].Overrides, after[i].Overrides);
        }
        AssertPartitionIsClean();

        MachineService CreateSystem() => new("paired", zones, static _ => { });

        static async Task SaveAsync(SettingsMachine machine, ISettings client, string group, params SettingEdit[] edits)
        {
            string id = await BeginAsync(client, group, edits);
            await AdvanceUntilEndAsync(machine, client, id);
            SettingsChange end = await UntilAsync(client, id);
            Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
        }

        static Task StartSystemAsync(SettingsMachine machine) => machine.RunAsync(static async settings =>
        {
            await settings.StartSystemAsync();
            return true;
        });
    }

    private const string Members = $"{TestSettings.Zone}, {TestSettings.Password}, {TestSettings.Networks}";

    private static async Task SetPasswordAsync(SettingsMachine machine, ISettings client, string path, string text, params SettingEdit[] edits)
    {
        string id = CreateId();
        Assert.IsEmpty(await client.SetPasswordsAsync(new PasswordsRequest(id, Clock, (await ReadAsync(client)).View, edits, [new SettingPassword(path, text)])).WaitAsync(ManagerHarness.Timeout));
        await AdvanceUntilEndAsync(machine, client, id);
        SettingsChange end = await UntilAsync(client, id);
        Assert.AreEqual(SettingsResult.Saved, end.Result, end.Error);
    }

    [TestMethod]
    public async Task TheNewDisk_HasThePasswordsOfTheStick()
    {
        TransferredSettings transferred;
        string? before;
        await using (SettingsMachine stick = new(Stick, members: Members))
        {
            await stick.StartAsync();
            ISettings client = stick.OpenEditor();
            await SetPasswordAsync(stick, client, "password", "earlier-55c0");
            await SetPasswordAsync(stick, client, "password", Password, new SettingEdit("zone", SettingEditKind.Set, "\"CET\""));
            await SetPasswordAsync(stick, client, "networks/home/password", InEntry, new SettingEdit("networks/home", SettingEditKind.Set, """{"ssid":"Home"}"""));
            transferred = (await ExportAllAsync(stick))!;
            before = await stick.StartAsync();
        }

        // The settings have only numbers. Nobody can apply the other file, and the message does not have a part of it.
        string settings = Encoding.UTF8.GetString(transferred.Settings), secrets = Encoding.UTF8.GetString(transferred.Secrets!);
        Assert.DoesNotContain("first-7c1e", settings);
        Assert.DoesNotContain(InEntry, settings);
        Assert.Contains(InEntry, secrets);
        Assert.DoesNotContain("earlier-55c0", secrets);
        Assert.DoesNotContain("7c1e", Assert.ThrowsExactly<InvalidDataException>(() => SettingsFile.Read(transferred.Secrets!)).ToString());
        Assert.DoesNotContain("CET", Assert.ThrowsExactly<InvalidDataException>(() => TransferredSecrets.Read(transferred.Settings)).ToString());

        await using (SettingsMachine disk = new(Disk, members: Members))
        {
            File.WriteAllBytes(OnPartition, transferred.Settings);
            File.WriteAllBytes(PasswordsOnPartition, transferred.Secrets!);
            using (var esp = new EspVolume(Path.Combine(_root, "esp"))) SettingsTransfer.Import(esp, new SettingsStore(disk.Root, TimeProvider.System), disk.Harness.Manager.Plan);
            string? after = await disk.StartAsync();
            Assert.AreEqual(before, after);
            Assert.Contains(InEntry, after!);
            Assert.IsEmpty((await disk.ReadAsync()).Problems);
        }
        AssertPartitionIsClean();

        // The memory of System does not need them any more.
        transferred.Clear();
        Assert.IsTrue(Array.TrueForAll(transferred.Secrets!, static value => value == 0));
    }

    /// <summary>The installation would succeed, and then the service on the disk could not work.</summary>
    [TestMethod]
    public async Task Export_RefusesALostPassword()
    {
        await using SettingsMachine machine = new(Stick, members: Members);
        await machine.StartAsync();
        await SetPasswordAsync(machine, machine.OpenEditor(), "password", Password);
        File.Delete(Path.Combine(Stick, "state", "secrets", Clock, "main.json"));
        Assert.AreEqual($"A password of {Clock} cannot be taken along. System does not have it any more. 'melody settings get {Clock}' shows which one is lost. Set it again, or set it to null.",
            (await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ExportAllAsync(machine))).Message);
    }

    [TestMethod]
    public async Task Export_RefusesAFormerTextSettingAtAPasswordPath()
    {
        await using SettingsMachine machine = new(Stick, members: Members);
        machine.Store("""{"password":"old-value"}""");
        InvalidDataException failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ExportAllAsync(machine));
        Assert.DoesNotContain("old-value", failure.Message);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Export_RefusesAPasswordThatNoLongerFits(bool fromKernel)
    {
        await using (SettingsMachine before = new(Stick, image: """{"zone":"Rome"}""", members: Members))
        {
            await before.StartAsync();
            await SetPasswordAsync(before, before.OpenEditor(), "password", Password);
        }

        await using SettingsMachine machine = new(Stick, image: fromKernel ? """{"zone":"Rome"}""" : """{"zone":"Paris"}""",
            members: Members, commandLine: fromKernel ? [new BootSetting(Clock, "zone", "Paris")] : []);
        Assert.AreEqual("""{"zone":"Paris","password":{"$secret":false}}""", await machine.StartAsync());
        InvalidDataException failure = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ExportAllAsync(machine));
        Assert.Contains($"A password of {Clock} cannot be taken along.", failure.Message);
        Assert.DoesNotContain("first-7c1e", failure.Message);
    }

    /// <summary>Old names and removed entries go along as they are: only the service on the new disk can convert them, and nothing is lost when that machine starts an older system.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)] // Its values do not count now, and they do after the installation.
    public async Task Export_HasWhatIsInTheFiles(bool isRescue)
    {
        const string values = """{"label1":"old name","label":"new","sources":{"gone":null,"a":{"order":2}},"unknown":[1,2.50]}""";
        await using SettingsMachine machine = new(Stick, members: ReplacedSettings.Members, mode: isRescue ? SettingsMode.Rescue : SettingsMode.Normal);
        machine.Store(values);
        JsonObject content = JsonNode.Parse((await ExportAsync(machine))!)!.AsObject();
        Assert.AreEqual($$$"""{"format":1,"groups":{"{{{Clock}}}":{{{values}}}}}""", content.ToJsonString());
    }

    [TestMethod]
    public async Task Export_HasTheValuesOfAnEarlierMelody()
    {
        await using SettingsMachine machine = new(Stick, members: """ "servers": { "description": "The servers.", "type": "array", "items": { "type": "string" }, "default": [] } """, id: "melody.time");
        Directory.CreateDirectory(Path.Combine(Stick, "state"));
        File.WriteAllText(Path.Combine(Stick, "state", "settings.json"), """{ "format": 1, "services": { "melody.time": { "servers": "a.example.com" } } }""");
        Assert.AreEqual("""{"format":1,"groups":{"melody.time":{"servers":["a.example.com"]}}}""", Encoding.UTF8.GetString((await ExportAsync(machine))!));
    }

    [TestMethod]
    public async Task Export_IsNothing_WhenTheMachineSetsNothing()
    {
        await using (SettingsMachine machine = new(Stick))
        {
            Assert.IsNull(await ExportAsync(machine));

            // Everything was reset.
            machine.Store("{}");
            Assert.IsNull(await ExportAsync(machine));

            // The settings of a package stay behind with it.
            machine.Store("""{"zone":"CET"}""");
            BootPlan plan = machine.Harness.Manager.Plan;
            Assert.IsNull(await machine.RunAsync(settings => settings.ExportAsync(plan with { Services = [] })));
        }

        // The files are those of a system in memory, which nobody has set.
        await using SettingsMachine inMemory = new(Stick, mode: SettingsMode.InMemory);
        Assert.IsNull(await ExportAsync(inMemory));
    }

    [TestMethod]
    public async Task Export_LeavesOutAPackageThatHadTheSameGroupName()
    {
        await using SettingsMachine machine = new(Stick);
        new SettingsStore(machine.Root, TimeProvider.System).Save(Clock, Clock, "nuget.org/Somebody", new JsonObject { ["zone"] = "CET" }, new SettingsAuthor("test"), []);
        Assert.IsNull(await ExportAsync(machine));
    }

    [TestMethod]
    public async Task Export_DoesNotSilentlyLeaveOutAnUnreadableGroup()
    {
        await using SettingsMachine machine = new(Stick);
        machine.Store(ClockValues);
        File.WriteAllText(Path.Combine(machine.Root, Clock, "main.json"), "not a revision");
        Assert.Contains("Change or reset them first.", (await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ExportAsync(machine))).Message);
    }

    /// <summary>The first revision on the disk needs space for its author and reason too.</summary>
    [TestMethod]
    public async Task Export_RefusesAGroupThatWouldNotFitOnTheDisk()
    {
        await using SettingsMachine machine = new(Stick);
        var values = new JsonObject { ["place"] = "" };
        var store = new SettingsStore(machine.Root, TimeProvider.System);
        var author = new SettingsAuthor("test");
        StoredRevision revision = store.Save(Clock, Clock, ServiceRule.ImageSigner, values, author, []).Revision;
        values["place"] = new string('a', SettingsStore.MaxLength - revision.ToJson().Length - 8);
        store.Save(Clock, Clock, ServiceRule.ImageSigner, values, author, []);
        await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ExportAsync(machine));
    }

    [TestMethod]
    public void WithoutAFile_NothingHappens()
    {
        Start(static step => Assert.Fail($"{step}"));
        Assert.IsFalse(Directory.Exists(Path.Combine(Disk, "state")));
    }

    [TestMethod]
    public void FirstStart_SavesTheSettings_AndErasesTheFile()
    {
        TransferAll();
        Start();
        AssertAllAreThere();
        StoredRevision revision = OpenDisk().Load(Clock, Clock, ServiceRule.ImageSigner).Current!;
        Assert.AreEqual((SystemContracts.Provider, (string?)null, "Taken along by melody setup"), (revision.By, revision.For, revision.Reason));
    }

    /// <summary>The first start has stored passwords before the power failed. A later password must not get the number of one of them.</summary>
    [TestMethod]
    public async Task LostPasswordsAfterAnInterruptedImport_GetNumbersOfTheirOwn()
    {
        TransferAll();
        Assert.ThrowsExactly<PowerCutException>(() => Start(static step =>
        {
            if (step == SettingsSaveStep.Archive) throw new PowerCutException();
        }));
        Assert.AreEqual(2, OpenDisk().LoadSecrets(Clock, Clock, ServiceRule.ImageSigner).Last);
        File.Delete(PasswordsOnPartition);
        Start();
        AssertPartitionIsClean();

        // Both numbers of the first start are gone. The next two stand for lost passwords.
        await using SettingsMachine machine = new(Disk, members: Members);
        Assert.AreEqual("""{"zone":"CET","password":{"$secret":false}}""", await machine.StartAsync());
        await SetPasswordAsync(machine, machine.OpenEditor(), "password", "third-08fa");
        Assert.AreEqual(5, OpenDisk().LoadSecrets(Clock, Clock, ServiceRule.ImageSigner).Last);
    }

    /// <summary>The power fails at any step of any group. The next start finishes the work, with the same result.</summary>
    [TestMethod]
    public void PowerCut_AtAnyStep_LosesNothing()
    {
        int cuts = 0;
        for (; ; cuts++)
        {
            TransferAll();
            int left = cuts;
            try
            {
                Start(_ =>
                {
                    if (left-- == 0) throw new PowerCutException();
                });
                break;
            }
            catch (PowerCutException)
            {
                Assert.IsTrue(File.Exists(OnPartition) && File.Exists(PasswordsOnPartition), "Not everything is saved yet.");
            }
            Start();
            AssertAllAreThere();
            Directory.Delete(Path.Combine(Disk, "state"), recursive: true);
        }
        AssertAllAreThere();
        Assert.IsGreaterThanOrEqualTo(3 * 5 + 1, cuts, "Each of the three groups has at least five steps, and the passwords have one more.");
    }

    /// <summary>Some groups were saved before the power has failed. A person can change them before the others arrive.</summary>
    [TestMethod]
    public void PowerCut_BetweenTwoGroups_OnlyTheOthersAreTaken()
    {
        TransferAll();
        OpenDisk().Save(Clock, Clock, ServiceRule.ImageSigner, new JsonObject { ["zone"] = "EST" }, new SettingsAuthor("test"), []);
        Start();
        Assert.AreEqual((1, """{"zone":"EST"}"""), Read(Clock));
        Assert.AreEqual((1, DisplayValues), Read(Display));
        Assert.AreEqual((1, MachineValues), Read(Machine));
        AssertPartitionIsClean();
    }

    /// <summary>Everything was saved, and then the file could not be erased. Meanwhile a person has changed a group, and reset another one.</summary>
    [TestMethod]
    public void PowerCut_BeforeTheErase_NewerSettingsStay()
    {
        TransferAll();
        byte[] content = File.ReadAllBytes(OnPartition), passwords = File.ReadAllBytes(PasswordsOnPartition);
        Start();
        OpenDisk().Save(Clock, Clock, ServiceRule.ImageSigner, new JsonObject { ["zone"] = "EST" }, new SettingsAuthor("test"), []);
        OpenDisk().Save(Clock, Display, ServiceRule.ImageSigner, [], new SettingsAuthor("test"), []);

        File.WriteAllBytes(OnPartition, content);
        File.WriteAllBytes(PasswordsOnPartition, passwords);
        Start();
        Assert.DoesNotContain(InEntry, File.ReadAllText(Path.Combine(Disk, "state", "secrets", Clock, "main.json")), "The password that a person has removed does not come back.");
        Assert.AreEqual((2, """{"zone":"EST"}"""), Read(Clock));
        Assert.AreEqual((2, "{}"), Read(Display));
        Assert.AreEqual((1, MachineValues), Read(Machine));
        AssertPartitionIsClean();
    }

    /// <summary>A reset before the first successful import must last, even if the group had no file at the time.</summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task AResetBeforeTheFirstSave_SurvivesTheRetry(bool rescue)
    {
        Transfer((Machine, MachineValues));
        if (!rescue) Start(static step =>
        {
            if (step == SettingsSaveStep.Write) throw new IOException("The disk is full.");
        });
        Assert.IsTrue(File.Exists(OnPartition));

        await using (SettingsMachine machine = new(Disk, mode: rescue ? SettingsMode.Rescue : SettingsMode.Normal, system: new MachineService("paired", _root, static _ => { })))
        {
            ISettings client = machine.OpenEditor();
            string id = await BeginAsync(client, Machine, new SettingEdit("name", SettingEditKind.Reset));
            Assert.AreEqual(SettingsResult.Saved, (await UntilAsync(client, id)).Result);
        }
        Start();
        Assert.AreEqual((1, "{}"), Read(Machine));
        AssertPartitionIsClean();
    }

    [TestMethod]
    public void AResetAfterTheCheck_IsNotReplaced()
    {
        Transfer((Clock, ClockValues));
        Start(step =>
        {
            if (step == SettingsSaveStep.Folders) OpenDisk().Save(Clock, Clock, ServiceRule.ImageSigner, [], new SettingsAuthor("test"), []);
        });
        Assert.AreEqual((1, "{}"), Read(Clock));
        Start();
        Assert.AreEqual((1, "{}"), Read(Clock));
        AssertPartitionIsClean();
    }

    /// <summary>The zeros are written, all of them or only some sectors, and the file still has its name.</summary>
    [TestMethod]
    [DataRow(false, 0, 1000)]
    [DataRow(false, 0, 20)]
    [DataRow(false, 20, 1000)]
    [DataRow(true, 0, 1000)]
    [DataRow(true, 0, 20)]
    [DataRow(true, 20, 1000)]
    public void PowerCut_InsideTheErase_ErasesTheRest(bool ofPasswords, int from, int to)
    {
        TransferAll();
        byte[] content = File.ReadAllBytes(OnPartition), passwords = File.ReadAllBytes(PasswordsOnPartition);
        Start();

        // The passwords go first. When only the settings have zeros, the passwords are gone already.
        byte[] erased = ofPasswords ? passwords : content;
        erased.AsSpan(from..Math.Min(to, erased.Length)).Clear();
        File.WriteAllBytes(OnPartition, content);
        if (ofPasswords) File.WriteAllBytes(PasswordsOnPartition, passwords);
        using (var log = new TestLog())
        {
            Start(WritesNothing);
            Assert.DoesNotContain(static entry => entry.Level >= LogLevel.Warn, log.Entries);
        }
        AssertAllAreThere();
    }

    /// <summary>The passwords are gone, and the settings still have their file with the numbers of the other machine.</summary>
    [TestMethod]
    public void PowerCut_BetweenTheTwoErases_ChangesNothing()
    {
        TransferAll();
        byte[] content = File.ReadAllBytes(OnPartition);
        Start();
        File.WriteAllBytes(OnPartition, content);
        Start(WritesNothing);
        AssertAllAreThere();
    }

    /// <summary>The disk can be asked once more to confirm what it has.</summary>
    private static void WritesNothing(SettingsSaveStep step) => Assert.AreEqual(SettingsSaveStep.Flush, step);

    /// <summary>The disk refuses to write one group. The file stays until a later start has saved this group too.</summary>
    [TestMethod]
    [DataRow(nameof(SettingsSaveStep.Folders))]
    [DataRow(nameof(SettingsSaveStep.Archive))]
    [DataRow(nameof(SettingsSaveStep.Write))]
    public void AFailedSave_KeepsTheFile(string failing)
    {
        TransferAll();
        int count = 0;
        Start(step =>
        {
            if (step.ToString() == failing && ++count == 2) throw new IOException("The disk is full.");
        });
        Assert.AreEqual((1, SavedClock), Read(Clock));
        Assert.IsNull(Read(Display));
        Assert.AreEqual((1, MachineValues), Read(Machine), "One group does not cost the others.");
        Assert.IsTrue(File.Exists(OnPartition));

        Start();
        AssertAllAreThere();
    }

    /// <summary>The settings have their names, and the disk does not confirm them: after a power cut they could be gone. So the file stays, also when only System starts again and still sees them.</summary>
    [TestMethod]
    public void AnUnconfirmedSave_KeepsTheFile()
    {
        TransferAll();
        Start(RefuseToConfirm);
        AssertStays();
        Start(RefuseToConfirm);
        AssertStays();

        Start();
        AssertAllAreThere();

        static void RefuseToConfirm(SettingsSaveStep step)
        {
            if (step is SettingsSaveStep.Written or SettingsSaveStep.Flush) throw new IOException("The disk does not answer.");
        }

        void AssertStays()
        {
            Assert.AreEqual((1, SavedClock), Read(Clock));
            Assert.IsTrue(File.Exists(OnPartition));
        }
    }

    [TestMethod]
    public void TheDiskMustConfirmTheWholeImport_EvenWhenEveryFileIsVisible()
    {
        TransferAll();
        Start(FailConfirmation);
        Assert.IsTrue(File.Exists(OnPartition));
        Start(FailConfirmation);
        Assert.IsTrue(File.Exists(OnPartition));
        Start();
        AssertAllAreThere();

        static void FailConfirmation(SettingsSaveStep step)
        {
            if (step == SettingsSaveStep.Flush) throw new IOException("The disk has not confirmed the folders.");
        }
    }

    /// <summary>The disk is full when the passwords come, so the group that names them does not come either.</summary>
    [TestMethod]
    public void PasswordsThatCannotBeSaved_KeepTheFiles()
    {
        TransferAll();
        Start(static step =>
        {
            if (step == SettingsSaveStep.Secrets) throw new IOException("The disk is full.");
        });
        Assert.IsNull(Read(Clock));
        Assert.AreEqual((1, DisplayValues), Read(Display));
        Assert.IsTrue(File.Exists(OnPartition) && File.Exists(PasswordsOnPartition));

        Start();
        AssertAllAreThere();
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void TheFirstStart_OverwritesTheWholeFileBeforeDeletingIt(bool ofPasswords)
    {
        TransferAll();
        string space = Path.Combine(_root, "space");
        File.CreateHardLink(space, ofPasswords ? PasswordsOnPartition : OnPartition);
        long length = new FileInfo(space).Length;
        Start();
        CollectionAssert.AreEqual(new byte[length], File.ReadAllBytes(space));
        AssertAllAreThere();
    }

    [TestMethod]
    public void AGroupThatTheImageDoesNotHave_IsOnlyAMessage()
    {
        Transfer((Clock, ClockValues), ("sample.gone", """{"text":"private"}"""));
        using (var log = new TestLog())
        {
            Start();
            TestLogEntry entry = log.Entries.Single(static entry => entry.Level >= LogLevel.Warn);
            Assert.Contains("sample.gone", entry.Message);
            Assert.DoesNotContain("private", entry.Message);
        }
        Assert.AreEqual((1, SavedClock), Read(Clock));
        Assert.IsFalse(Directory.Exists(Path.Combine(Disk, "state", "settings", "sample.gone")));
        AssertPartitionIsClean();
    }

    /// <summary>Nobody can use such a file later either, and it can still have something private.</summary>
    [TestMethod]
    [DataRow("")]
    [DataRow("private")]
    [DataRow("[]")]
    [DataRow("""{ "format": 2, "groups": { "sample.clock": { "zone": "private" } } }""")]
    [DataRow("""{ "format": 1 }""")]
    [DataRow("""{ "format": 1, "groups": { "private\ntext": {} } }""")]
    [DataRow("""{ "format": 1, "groups": { "sample.clock": null } }""")]
    [DataRow("""{ "format": 1, "groups": { "sample.clock": "private" } }""")]
    [DataRow("""{ "format": 1, "groups": { "sample.clock": { "zone": "private" }, "sample.clock": {} } }""")]
    [DataRow("""{ "format": 1, "groups": { "sample.clock": { "zone": "private", "zone": "a" } } }""")]
    [DataRow("""{ "format": 1, "groups": { "sample.clock": { "zone": "\ud800private" } } }""")]
    public void AnUnusableFile_IsErased(string content)
    {
        File.WriteAllText(OnPartition, content);
        using (var log = new TestLog())
        {
            Start();
            Assert.DoesNotContain("private", log.Entries.Single(static entry => entry.Level >= LogLevel.Warn).Message);
        }
        Assert.IsNull(Read(Clock));
        AssertPartitionIsClean();
    }

    /// <summary>The settings count without the passwords, and the service and a person see that these are lost. Nobody mistakes them for passwords that nobody has set.</summary>
    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("private")]
    [DataRow("""{ "format": 2, "secrets": {} }""")]
    [DataRow("""{ "format": 1, "groups": { "sample.clock": { "zone": "private" } } }""")]
    [DataRow("""{ "format": 1, "secrets": { "sample.clock": null } }""")]
    [DataRow("""{ "format": 1, "secrets": { "sample.clock": { "private": {} } } }""")]
    [DataRow("""{ "format": 1, "secrets": { "sample.clock": { "14": null } } }""")]
    [DataRow("""{ "format": 1, "secrets": { "sample.clock": { "0": { "path": "password", "belongsTo": "{}", "text": "private" } } } }""")]
    [DataRow("""{ "format": 1, "secrets": { "sample.clock": { "14": { "path": "password", "belongsTo": "private", "text": "private" } } } }""")]
    [DataRow("""{ "format": 1, "secrets": { "sample.clock": { "14": { "path": "password", "belongsTo": "{}", "text": "" } } } }""")]
    [DataRow("""{ "format": 1, "secrets": { "sample.clock": { "14": { "path": "password", "belongsTo": "{}", "text": "\ud800private" } } } }""")]
    [DataRow("""{ "format": 1, "secrets": { "sample.clock": { "14": { "path": "password", "belongsTo": "{}", "text": "private\n" } } } }""")]
    public async Task UnusablePasswords_AreErased_AndAreLost(string? content)
    {
        TransferAll();
        if (content is null) File.Delete(PasswordsOnPartition);
        else File.WriteAllText(PasswordsOnPartition, content);
        using (var log = new TestLog())
        {
            Start();
            TestLogEntry[] entries = [.. log.Entries.Where(static entry => entry.Level >= LogLevel.Warn)];
            Assert.HasCount(content is null ? 0 : 1, entries);
            foreach (TestLogEntry entry in entries) Assert.DoesNotContain("private", entry.Message);
        }
        Assert.AreEqual((1, SavedClock), Read(Clock));
        AssertPartitionIsClean();

        await using SettingsMachine machine = new(Disk, members: Members);
        Assert.AreEqual("""{"zone":"CET","password":{"$secret":false}}""", await machine.StartAsync());
        SettingProblem[] problems = (await machine.ReadAsync()).Problems;
        Assert.AreSequenceEqual(new[] { "networks/home/password", "password" }, problems.Select(static problem => problem.Path).Where(static path => path.EndsWith("password")).Order(StringComparer.Ordinal));

        // A new password gets a number that neither of the lost ones has.
        ISettings client = machine.OpenEditor();
        await SetPasswordAsync(machine, client, "password", "third-08fa");
        Assert.IsTrue(await machine.StartAsync() is { } given && given.Contains("third-08fa") && !given.Contains("home"));
    }

    [TestMethod]
    public void TooMuch_IsErased_AndCostsOnlyItsGroup()
    {
        Transfer((Clock, $$"""{"zone":"{{new string('a', SettingsStore.MaxLength)}}"}"""), (Display, DisplayValues));
        Start();
        Assert.IsNull(Read(Clock));
        Assert.AreEqual((1, DisplayValues), Read(Display));
        AssertPartitionIsClean();

        // The last block is shorter than the ones before it. It must not be left readable or padded.
        byte[] oversized = new byte[8 * SettingsStore.MaxLength + 1];
        oversized.AsSpan().Fill(42);
        File.WriteAllBytes(OnPartition, oversized);
        string space = Path.Combine(_root, "oversized");
        File.CreateHardLink(space, OnPartition);
        Start();
        AssertPartitionIsClean();
        CollectionAssert.AreEqual(new byte[oversized.Length], File.ReadAllBytes(space));
    }

    private sealed class PowerCutException : Exception;
}
