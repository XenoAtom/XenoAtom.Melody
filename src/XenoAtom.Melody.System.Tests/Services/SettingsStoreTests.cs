// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Nodes;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The files with what this machine sets: what a save leaves when it fails, and what counts when a file is damaged.</summary>
[TestClass]
public sealed class SettingsStoreTests
{
    private const string Clock = "sample.clock", Display = "sample.clock.display", Image = "image", Owner = "nuget.org/Somebody";

    private static readonly DateTimeOffset s_time = new(2026, 12, 24, 9, 12, 0, TimeSpan.Zero);

    private string _folder = null!;
    private SettingsSaveStep[] _failing = [];

    private string Root => Path.Combine(_folder, "state", "settings");

    private string MainFile => Path.Combine(Root, Clock, "main.json");

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-settings-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public void NewMachine_HasSetNothing()
    {
        Assert.AreEqual(new StoredSettings(null, null), CreateStore().Load(Clock, Clock, Image));
        Assert.IsFalse(Directory.Exists(Path.Combine(_folder, "state")));
        Assert.IsFalse(CreateStore().Delete(Clock));
    }

    [TestMethod]
    public void Save_KeepsTheValuesAndWhoChangedThem()
    {
        SavedSettings saved = CreateStore().Save(Clock, Clock, Image, Values("""{ "greeting": "Grüße", "zones": { "a/b": null } }"""), new SettingsAuthor("melody.devlink", "lab-pc", "For the test rack"), []);
        Assert.IsNull(saved.Notice);

        StoredSettings loaded = CreateStore().Load(Clock, Clock, Image);
        Assert.IsNull(loaded.Problem);
        StoredRevision revision = loaded.Current!;
        Assert.AreEqual((1, s_time, "melody.devlink", "lab-pc", "For the test rack", Image), (revision.Revision, revision.Time, revision.By, revision.For, revision.Reason, revision.Owner));

        // A null hides an entry of the image, so it has to come back.
        AssertValues("""{"greeting":"Grüße","zones":{"a/b":null}}""", loaded);
        AssertValues("""{"greeting":"Grüße","zones":{"a/b":null}}""", new StoredSettings(saved.Revision, null));

        // The version 0 is what the machine had before, so that somebody can go back to it.
        AssertFiles("earlier/main.0.json", "main.json");
        JsonNode first = JsonNode.Parse(File.ReadAllBytes(Path.Combine(Root, Clock, "earlier", "main.0.json")))!;
        Assert.AreEqual("""{"format":1,"revision":0,"time":"2026-12-24T09:12:00+00:00","by":"melody.system","service":"sample.clock","group":"sample.clock","owner":"image","values":{}}""", first.ToJsonString().Replace("\\u002B", "+"));
    }

    [TestMethod]
    public void VersionZero_HasTheInitialValues()
    {
        CreateStore().Save(Clock, Clock, Image, Values("""{ "greeting": "new" }"""), new SettingsAuthor("test"), Values("""{ "greeting": "of settings.json" }"""));
        Assert.AreEqual("""{"greeting":"of settings.json"}""", ReadValues("earlier/main.0.json"));
    }

    [TestMethod]
    public void EachGroup_HasFilesOfItsOwn()
    {
        SettingsStore store = CreateStore();
        Save(store, "a");
        store.Save(Clock, Display, Image, Values("""{ "size": 1 }"""), new SettingsAuthor("test"), []);
        Save(store, "b");
        AssertValues("""{"greeting":"b"}""", store.Load(Clock, Clock, Image));
        AssertValues("""{"size":1}""", store.Load(Clock, Display, Image));
        AssertFiles("display.json", "earlier/display.0.json", "earlier/main.0.json", "earlier/main.1.json", "main.json");

        Assert.ThrowsExactly<ArgumentException>(() => store.Load(Clock, "sample.clock.main", Image));
        Assert.ThrowsExactly<ArgumentException>(() => store.Load(Clock, "sample.zone", Image));
        Assert.ThrowsExactly<ArgumentException>(() => store.Save(Clock, "sample.clock.a.b", Image, [], new SettingsAuthor("test"), []));
        Assert.ThrowsExactly<ArgumentException>(() => store.Delete("../state"));
    }

    [TestMethod]
    public void OnlyTenEarlierVersions_Stay()
    {
        SettingsStore store = CreateStore();
        store.Save(Clock, Display, Image, [], new SettingsAuthor("test"), []);
        File.WriteAllText(Path.Combine(Root, Clock, ".main.json.tmp.0123"), "Left by a power cut");
        File.WriteAllText(Path.Combine(Root, Clock, "earlier", ".main.3.json.tmp.0123"), "Left by a power cut");
        File.WriteAllText(Path.Combine(Root, Clock, "earlier", "main.text.json"), "Not a version");
        for (int i = 1; i <= 12; i++) Save(store, $"value {i}");

        string[] earlier = [.. Enumerable.Range(2, SettingsStore.MaxEarlier).Select(static number => $"earlier/main.{number}.json")];
        AssertFiles([.. earlier, "earlier/display.0.json", "earlier/main.text.json", "display.json", "main.json"]);
        Assert.AreEqual(12, store.Load(Clock, Clock, Image).Current!.Revision);
        Assert.AreEqual("""{"greeting":"value 11"}""", ReadValues("earlier/main.11.json"));
    }

    [TestMethod]
    public void AtMostFiveEarlierVersionsAreFromTheService_EvenWhenThereIsRoom()
    {
        SettingsStore store = CreateStore();
        for (int i = 1; i <= 8; i++) store.Save(Clock, Clock, Image, new JsonObject { ["greeting"] = $"service {i}" }, new SettingsAuthor(Clock), []);
        Assert.AreSequenceEqual(new[] { 8, 7, 6, 5, 4, 3, 0 }, store.LoadHistory(Clock, Clock, Image).Select(static version => version.Revision));
        Save(store, "person");
        Assert.AreSequenceEqual(new[] { 9, 8, 7, 6, 5, 4, 0 }, store.LoadHistory(Clock, Clock, Image).Select(static version => version.Revision));
    }

    [TestMethod]
    public void ChangesOfTheServiceItself_LeavePlaceForTheOthers()
    {
        SettingsStore store = CreateStore();
        for (int i = 1; i <= 8; i++) Save(store, $"person {i}");
        for (int i = 9; i <= 30; i++) store.Save(Clock, Clock, Image, Values($$"""{ "greeting": "service {{i}}" }"""), new SettingsAuthor(Clock), []);

        // Five of a person, and five of the service.
        AssertFiles([.. Enumerable.Range(4, 5).Concat(Enumerable.Range(25, 5)).Select(static number => $"earlier/main.{number}.json"), "main.json"]);
        for (int i = 31; i <= 36; i++) Save(store, $"person {i}");
        AssertFiles([.. Enumerable.Range(26, 10).Select(static number => $"earlier/main.{number}.json"), "main.json"]);

        // A PC with the name of the service is not the service, and neither is a service that calls for a PC.
        for (int i = 37; i <= 50; i++) store.Save(Clock, Clock, Image, Values($$"""{ "greeting": "pc {{i}}" }"""), new SettingsAuthor(Clock, Clock), []);
        AssertFiles([.. Enumerable.Range(40, 10).Select(static number => $"earlier/main.{number}.json"), "main.json"]);
    }

    [TestMethod]
    public void OnlyTheOwner_CanReadTheFiles()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows has no such modes.");
            return;
        }

        SettingsStore store = CreateStore();
        Save(store, "a");
        Save(store, "b");
        const UnixFileMode ReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        foreach (string folder in (string[])[Root, Path.Combine(Root, Clock), Path.Combine(Root, Clock, "earlier")]) Assert.AreEqual(ReadWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(folder), folder);
        foreach (string file in Directory.GetFiles(Root, "*", SearchOption.AllDirectories)) Assert.AreEqual(ReadWrite, File.GetUnixFileMode(file), file);

        // The states of the services are beside it, and each service has to get to its own.
        Assert.IsTrue(File.GetUnixFileMode(Path.Combine(_folder, "state")).HasFlag(UnixFileMode.OtherExecute));
    }

    [TestMethod]
    [DataRow((int)SettingsSaveStep.Folders)]
    [DataRow((int)SettingsSaveStep.Archive)]
    [DataRow((int)SettingsSaveStep.Write)]
    public void FailureBeforeTheNewVersion_LeavesTheOldOne(int number)
    {
        var step = (SettingsSaveStep)number;
        SettingsStore store = CreateStore();
        FailSave(store, step);
        Assert.AreEqual(new StoredSettings(null, null), store.Load(Clock, Clock, Image));

        Save(store, "a");
        FailSave(store, step);
        Assert.AreEqual(1, store.Load(Clock, Clock, Image).Current!.Revision);
        AssertValues("""{"greeting":"a"}""", CreateStore().Load(Clock, Clock, Image));

        // The next attempt finds what the failed one has left.
        Save(store, "c");
        AssertValues("""{"greeting":"c"}""", CreateStore().Load(Clock, Clock, Image));
        Assert.AreEqual(2, store.Load(Clock, Clock, Image).Current!.Revision);
        AssertFiles("earlier/main.0.json", "earlier/main.1.json", "main.json");
    }

    [TestMethod]
    public void DiskThatConfirmsAtTheSecondAttempt_HasSavedIt()
    {
        SettingsStore store = CreateStore();
        _failing = [SettingsSaveStep.Written];
        Assert.IsNull(Save(store, "a").Notice);
        AssertValues("""{"greeting":"a"}""", store.Load(Clock, Clock, Image));
    }

    [TestMethod]
    public void DiskThatDoesNotConfirm_TakesNoFurtherChangeOfTheGroup()
    {
        SettingsStore store = CreateStore();
        _failing = [SettingsSaveStep.Written, SettingsSaveStep.Flush];
        SavedSettings saved = Save(store, "a");
        Assert.AreEqual(1, saved.Revision.Revision);
        Assert.AreEqual("The disk does not confirm the new version, so a power cut can bring the old one back: The test lets Flush fail.", saved.Notice);
        AssertValues("""{"greeting":"a"}""", store.Load(Clock, Clock, Image));

        FailSave(store, SettingsSaveStep.Flush);
        AssertValues("""{"greeting":"a"}""", store.Load(Clock, Clock, Image));

        // Another group is not concerned. And as soon as the disk confirms, everything goes on.
        _failing = [SettingsSaveStep.Flush];
        Assert.IsNull(store.Save(Clock, Display, Image, [], new SettingsAuthor("test"), []).Notice);
        _failing = [];
        Assert.AreEqual(2, Save(store, "b").Revision.Revision);
        _failing = [SettingsSaveStep.Flush];
        Assert.AreEqual(3, Save(store, "c").Revision.Revision);
    }

    [TestMethod]
    public void FailureToDeleteOldVersions_ChangesNothing()
    {
        SettingsStore store = CreateStore();
        _failing = [SettingsSaveStep.Prune];
        for (int i = 0; i < 12; i++) Assert.IsNull(Save(store, "a").Notice);
        Assert.HasCount(12, Directory.GetFiles(Path.Combine(Root, Clock, "earlier")));
        _failing = [];
        Save(store, "b");
        Assert.HasCount(SettingsStore.MaxEarlier, Directory.GetFiles(Path.Combine(Root, Clock, "earlier")));
    }

    [TestMethod]
    [DataRow("", "It is not the JSON that System writes.")]
    [DataRow("null", "It has no format.")]
    [DataRow("[1]", "It has no format.")]
    [DataRow("""{ "revision": 2 }""", "It has no format.")]
    [DataRow("""{ "format": 0 }""", "It has no format.")]
    [DataRow("""{ "format": "1" }""", "It has no format.")]
    [DataRow("""{ "format": 1, "revision": 2 }""", "It is not the JSON that System writes.")]
    [DataRow("""{ "format": 1, "revision": 2, "time": "2026-12-24T09:12:00Z", "by": null, "service": "sample.clock", "group": "sample.clock", "owner": "image", "values": {} }""", "It is not the JSON that System writes.")]
    [DataRow("""{ "format": 1, "revision": 2, "time": "2026-12-24T09:12:00Z", "by": "x", "service": "sample.clock", "group": "sample.clock", "owner": "image", "values": null }""", "It is not the JSON that System writes.")]
    [DataRow("""{ "format": 1, "revision": 2, "time": "2026-12-24T09:12:00Z", "by": "x", "service": "sample.clock", "group": "sample.clock", "owner": "image", "values": { "private-key": 1, "private-key": 2 } }""", "It is not the JSON that System writes.")]
    [DataRow("""{ "format": 1, "revision": -1, "time": "2026-12-24T09:12:00Z", "by": "x", "service": "sample.clock", "group": "sample.clock", "owner": "image", "values": {} }""", "It has a number that no version has.")]
    [DataRow("""{ "format": 1, "revision": 2147483647, "time": "2026-12-24T09:12:00Z", "by": "x", "service": "sample.clock", "group": "sample.clock", "owner": "image", "values": {} }""", "It has a number that no version has.")]
    [DataRow("""{ "format": 1, "revision": 2, "time": "2026-12-24T09:12:00Z", "by": "x", "service": "sample.clock", "group": "sample.clock", "owner": "image", "values": { "greeting": "\ud800" } }""", "It is not the JSON that System writes.")]
    [DataRow("too long", "It has more than 49152 bytes.")]
    public void DamagedFile_StaysBesideTheNextVersion(string content, string reason)
    {
        if (content == "too long") content = new string(' ', SettingsStore.MaxLength + 1);
        SettingsStore store = CreateStore();
        Save(store, "a");
        store.Save(Clock, Display, Image, Values("""{ "size": 1 }"""), new SettingsAuthor("test"), []);
        Save(store, "b");
        File.WriteAllText(MainFile, content);

        StoredSettings loaded = CreateStore().Load(Clock, Clock, Image);
        AssertValues("""{"greeting":"a"}""", loaded);
        Assert.AreEqual($"The file with the settings of this machine cannot be used: {reason} The earlier version 1 counts instead.", loaded.Problem);
        AssertValues("""{"size":1}""", store.Load(Clock, Display, Image));
        Assert.IsNull(store.Load(Clock, Display, Image).Problem);

        // The number of the damaged file is not known. It has the number of the version that has replaced it.
        Assert.AreEqual(2, Save(store, "c").Revision.Revision);
        Assert.AreEqual(content, File.ReadAllText(Path.Combine(Root, Clock, "earlier", "main.2.bad")));
        Assert.IsNull(store.Load(Clock, Clock, Image).Problem);
        AssertValues("""{"greeting":"c"}""", store.Load(Clock, Clock, Image));
        Assert.AreEqual(3, Save(store, "d").Revision.Revision);
        AssertFiles("display.json", "earlier/display.0.json", "earlier/main.0.json", "earlier/main.1.json", "earlier/main.2.bad", "earlier/main.2.json", "main.json");
    }

    [TestMethod]
    public void DamagedEarlierVersions_AreSkipped()
    {
        SettingsStore store = CreateStore();
        foreach (string value in (string[])["a", "b", "c", "d"]) Save(store, value);
        string earlier = Path.Combine(Root, Clock, "earlier");
        File.WriteAllText(MainFile, "{");
        File.WriteAllText(Path.Combine(earlier, "main.3.json"), "{");
        File.Copy(Path.Combine(earlier, "main.1.json"), Path.Combine(earlier, "main.2.json"), overwrite: true);
        AssertValues("""{"greeting":"a"}""", store.Load(Clock, Clock, Image));

        File.Delete(Path.Combine(earlier, "main.1.json"));
        File.Delete(Path.Combine(earlier, "main.0.json"));
        StoredSettings loaded = store.Load(Clock, Clock, Image);
        Assert.IsNull(loaded.Current);
        Assert.AreEqual("The file with the settings of this machine cannot be used: It is not the JSON that System writes. No earlier version can be used either, so this machine sets nothing.", loaded.Problem);
        Assert.AreEqual(4, Save(store, "e").Revision.Revision);
    }

    [TestMethod]
    public void PowerCutWhileADamagedFileIsReplaced_LeavesTheEarlierVersion()
    {
        SettingsStore store = CreateStore();
        Save(store, "a");
        Save(store, "b");
        File.WriteAllText(MainFile, "{");
        FailSave(store, SettingsSaveStep.Write);
        Assert.IsFalse(File.Exists(MainFile));

        StoredSettings loaded = CreateStore().Load(Clock, Clock, Image);
        AssertValues("""{"greeting":"a"}""", loaded);
        Assert.AreEqual("The file with the settings of this machine is gone. The earlier version 1 counts instead.", loaded.Problem);
        Assert.AreEqual(3, Save(store, "c").Revision.Revision);
        Assert.IsTrue(File.Exists(Path.Combine(Root, Clock, "earlier", "main.2.bad")));
        Assert.IsNull(store.Load(Clock, Clock, Image).Problem);
    }

    [TestMethod]
    public void AFileOfAnotherGroupOrService_DoesNotCount()
    {
        SettingsStore store = CreateStore();
        Save(store, "here");
        store.Save(Clock, Display, Image, [], new SettingsAuthor("test"), []);
        store.Save("sample.zone", "sample.zone", Image, [], new SettingsAuthor("test"), []);
        foreach ((string service, string group, string file) in new[] { (Clock, Display, "display.json"), ("sample.zone", "sample.zone", "main.json") })
        {
            File.Copy(MainFile, Path.Combine(Root, service, file), overwrite: true);
            StoredSettings loaded = store.Load(service, group, Image);
            Assert.IsNotNull(loaded.Problem);
            AssertValues("{}", loaded);
        }
    }

    [TestMethod]
    public void LastPossibleRevision_IsNotReplacedByOneThatCannotBeRead()
    {
        SettingsStore store = CreateStore();
        Save(store, "a");
        JsonNode file = JsonNode.Parse(File.ReadAllBytes(MainFile))!;
        file["revision"] = StoredRevision.MaxRevision;
        File.WriteAllText(MainFile, file.ToJsonString());
        Assert.ThrowsExactly<InvalidDataException>(() => Save(store, "b"));
        AssertValues("""{"greeting":"a"}""", store.Load(Clock, Clock, Image));
    }

    [TestMethod]
    public void FileOfANewerFormat_IsNeverReplaced()
    {
        SettingsStore store = CreateStore();
        Save(store, "a");
        Save(store, "b");
        const string newer = """{ "format": 2, "sets": [] }""";
        File.WriteAllText(MainFile, newer);

        StoredSettings loaded = store.Load(Clock, Clock, Image);
        AssertValues("""{"greeting":"a"}""", loaded);
        Assert.AreEqual("The file with the settings of this machine has the format 2, and this version of Melody reads the format 1. The earlier version 1 counts instead.", loaded.Problem);
        InvalidDataException exception = Assert.ThrowsExactly<InvalidDataException>(() => Save(store, "c"));
        Assert.AreEqual($"{loaded.Problem} So this version of Melody cannot change them.", exception.Message);
        Assert.AreEqual(newer, File.ReadAllText(MainFile));
        AssertFiles("earlier/main.0.json", "earlier/main.1.json", "main.json");
    }

    [TestMethod]
    public void WhatThisVersionDoesNotKnow_StaysInTheEarlierVersion()
    {
        Save(CreateStore(), "a");
        string content = File.ReadAllText(MainFile).Replace("\"by\"", "\"allowedBy\": \"somebody\",\n  \"by\"");
        File.WriteAllText(MainFile, content);
        SettingsStore store = CreateStore();
        AssertValues("""{"greeting":"a"}""", store.Load(Clock, Clock, Image));
        Save(store, "b");
        Assert.AreEqual(content, File.ReadAllText(Path.Combine(Root, Clock, "earlier", "main.1.json")));
    }

    [TestMethod]
    public void AnotherOwner_InheritsNothing()
    {
        SettingsStore store = CreateStore();
        Save(store, "of the first owner", Owner);
        StoredSettings loaded = store.Load(Clock, Clock, "nuget.org/Another");
        Assert.IsNull(loaded.Current);
        Assert.AreEqual("The settings that this machine has under this name belong to a service from 'nuget.org/Somebody'. They do not count for the one from 'nuget.org/Another'.", loaded.Problem);
        Assert.IsNull(store.Load(Clock, Clock, Image).Current);
        AssertValues("""{"greeting":"of the first owner"}""", store.Load(Clock, Clock, Owner));

        // Also not from an earlier version.
        Assert.AreEqual(2, Save(store, "of the second owner", "nuget.org/Another").Revision.Revision);
        AssertValues("""{"greeting":"of the second owner"}""", store.Load(Clock, Clock, "nuget.org/Another"));
        File.WriteAllText(MainFile, "{");
        Assert.IsNull(store.Load(Clock, Clock, "nuget.org/Another").Current);
    }

    [TestMethod]
    public void TooLargeValues_AreNotSaved()
    {
        SettingsStore store = CreateStore();
        Save(store, "a");
        InvalidDataException exception = Assert.ThrowsExactly<InvalidDataException>(() => Save(store, new string('x', SettingsStore.MaxLength)));
        Assert.Contains("at most 49152 are possible", exception.Message);
        AssertValues("""{"greeting":"a"}""", store.Load(Clock, Clock, Image));
        AssertFiles("earlier/main.0.json", "main.json");
    }

    [TestMethod]
    public void Link_IsNotFollowed()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("A link needs a right on Windows.");
        SettingsStore store = CreateStore();
        Save(store, "a");
        string other = Path.Combine(_folder, "other.json");
        File.Move(MainFile, other);
        File.CreateSymbolicLink(MainFile, other);
        Assert.IsNotNull(store.Load(Clock, Clock, Image).Problem);

        string content = File.ReadAllText(other);
        Save(store, "b");
        Assert.AreEqual(content, File.ReadAllText(other));
        Assert.IsNull(new FileInfo(MainFile).LinkTarget);
        AssertValues("""{"greeting":"b"}""", store.Load(Clock, Clock, Image));
        Save(store, "c");
        File.WriteAllText(MainFile, "{");
        AssertValues("""{"greeting":"b"}""", store.Load(Clock, Clock, Image));
        Assert.AreEqual(content, File.ReadAllText(other));

        Directory.Move(Path.Combine(Root, Clock), Path.Combine(_folder, "other"));
        Directory.CreateSymbolicLink(Path.Combine(Root, Clock), Path.Combine(_folder, "other"));
        Assert.IsNull(store.Load(Clock, Clock, Image).Current);
        Assert.IsNotNull(store.Load(Clock, Clock, Image).Problem);
        Assert.Throws<Exception>(() => Save(store, "c"));
    }

    [TestMethod]
    public void AGoodFile_DoesNotNeedItsHistory()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("A link needs a right on Windows.");
        SettingsStore store = CreateStore();
        Save(store, "a");
        string history = Path.Combine(Root, Clock, "earlier"), other = Path.Combine(_folder, "other");
        Directory.Move(history, other);
        Directory.CreateSymbolicLink(history, other);

        AssertValues("""{"greeting":"a"}""", store.Load(Clock, Clock, Image));
        Assert.Throws<Exception>(() => Save(store, "b"));
        AssertValues("""{"greeting":"a"}""", store.Load(Clock, Clock, Image));
    }

    [TestMethod]
    public void Delete_TakesAllGroupsWithTheirEarlierVersions()
    {
        SettingsStore store = CreateStore();
        Save(store, "a");
        store.Save(Clock, Display, Image, [], new SettingsAuthor("test"), []);
        store.Save("sample.zone", "sample.zone", Image, Values("""{ "zone": "x" }"""), new SettingsAuthor("test"), []);
        Directory.CreateDirectory(Path.Combine(Root, ".deleting-sample.gone-0123", "earlier"));
        Assert.IsTrue(store.Delete(Clock));
        CollectionAssert.AreEqual((string[])["sample.zone"], Directory.GetFileSystemEntries(Root).Select(Path.GetFileName).ToArray());
        Assert.IsFalse(store.Delete(Clock));
        Assert.AreEqual(new StoredSettings(null, null), store.Load(Clock, Clock, Image));
        AssertValues("""{"zone":"x"}""", store.Load("sample.zone", "sample.zone", Image));
    }

    [TestMethod]
    public void History_HasTheVersionsThatCanBeUsed()
    {
        SettingsStore store = CreateStore();
        Assert.IsEmpty(store.LoadHistory(Clock, Clock, Image));
        for (int i = 1; i <= 13; i++) Save(store, $"value {i}");
        Assert.AreEqual("13 12 11 10 9 8 7 6 5 4 3", Describe(Image));
        Assert.IsEmpty(store.LoadHistory(Clock, Display, Image));
        Assert.IsEmpty(store.LoadHistory(Clock, Clock, Owner));

        // The save that fails has already put the version that counts among the earlier ones.
        FailSave(store, SettingsSaveStep.Write);
        Assert.IsTrue(File.Exists(Path.Combine(Root, Clock, "earlier", "main.13.json")));
        Assert.AreEqual("13 12 11 10 9 8 7 6 5 4 3", Describe(Image));

        File.WriteAllText(MainFile, "{");
        File.WriteAllText(Path.Combine(Root, Clock, "earlier", "main.11.json"), "{");
        Assert.AreEqual("13 12 10 9 8 7 6 5 4 3", Describe(Image));

        // An owner sees neither the versions of another one, nor that there are some.
        store = CreateStore();
        Save(store, "of a package", Owner);
        Assert.AreEqual("14", Describe(Owner));
        Assert.IsEmpty(store.LoadHistory(Clock, Clock, Image));

        string Describe(string owner) => string.Join(' ', store.LoadHistory(Clock, Clock, owner).Select(static version => version.Revision));
    }

    private SettingsStore CreateStore() => new(Root, new FixedTime(), step =>
    {
        if (_failing.Contains(step)) throw new IOException($"The test lets {step} fail.");
    });

    private static SavedSettings Save(SettingsStore store, string value, string owner = Image) =>
        store.Save(Clock, Clock, owner, new JsonObject { ["greeting"] = value }, new SettingsAuthor("test"), []);

    private void FailSave(SettingsStore store, SettingsSaveStep step)
    {
        _failing = [step];
        IOException exception = Assert.ThrowsExactly<IOException>(() => Save(store, "failed"));
        Assert.AreEqual($"The test lets {step} fail.", exception.Message);
        _failing = [];
    }

    private static JsonObject Values(string json) => JsonNode.Parse(json)!.AsObject();

    private static void AssertValues(string json, StoredSettings settings) => Assert.IsTrue(JsonNode.DeepEquals(Values(json), settings.Current!.Values), settings.Current.Values.ToJsonString());

    private string ReadValues(string file) => JsonNode.Parse(File.ReadAllBytes(Path.Combine(Root, Clock, file)))!["values"]!.ToJsonString();

    private void AssertFiles(params string[] files)
    {
        string folder = Path.Combine(Root, Clock);
        string[] found = [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/')).Order(StringComparer.Ordinal)];
        Assert.AreEqual(string.Join(' ', files.Order(StringComparer.Ordinal)), string.Join(' ', found));
    }

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => s_time;
    }
}
