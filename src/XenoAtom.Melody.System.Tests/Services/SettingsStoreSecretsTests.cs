// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The files with the passwords: a group never names one whose text is missing, and a text that no group names goes away.</summary>
[TestClass]
public sealed class SettingsStoreSecretsTests
{
    private const string Clock = "sample.clock", Display = "sample.clock.display", Image = "image", Zone = """{"zone":"Europe/Paris"}""";

    // A text that is nowhere else, so a search in all files finds each copy of it.
    private const string First = "first-7c1e \"é\\\" 😀", Second = "second-93ab", Third = "third-5d20";

    private static readonly SettingsSchema s_schema = SettingsSchema.Parse(TestSettings.Json(TestSettings.Schema(Clock, $"{TestSettings.Zone}, {TestSettings.Password}")));

    private string _folder = null!;
    private Action<SettingsSaveStep>? _onStep;

    private string State => Path.Combine(_folder, "state");

    private string GroupFile => Path.Combine(State, "settings", Clock, "main.json");

    private string SecretsFile => Path.Combine(State, "secrets", Clock, "main.json");

    [TestInitialize]
    public void CreateFolder() => _folder = Directory.CreateTempSubdirectory("melody-secrets-").FullName;

    [TestCleanup]
    public void DeleteFolder() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public void TheGroupHasTheNumber_AndAnotherFileHasTheText()
    {
        SettingsStore store = CreateStore();
        Assert.IsNull(store.LoadSecrets(Clock, Clock, Image).Problem);
        Assert.AreEqual(0, store.LoadSecrets(Clock, Clock, Image).Last);
        Save(store, 1, First);

        StoredSecrets secrets = CreateStore().LoadSecrets(Clock, Clock, Image);
        Assert.AreEqual((1, null, "1"), (secrets.Last, secrets.Problem, string.Join(' ', secrets.Numbers)));
        Assert.IsNull(FindProblem(secrets, 1, "password", Zone));
        Assert.AreEqual("System does not have this password any more. Set it again.", FindProblem(secrets, 1, "other", Zone));
        Assert.AreEqual("System does not have this password any more. Set it again.", FindProblem(secrets, 2, "password", Zone));
        Assert.AreEqual("This password was set for another 'zone' than now. Set it again together with 'zone', or set it to null if there is none.", FindProblem(secrets, 1, "password", """{"zone":"Asia/Tokyo"}"""));
        Assert.AreEqual(First, ReadText(CreateStore(), 1));

        // The settings of a service are a text in its start message, so everything in them is written as JSON twice.
        Assert.AreEqual(JsonSerializer.SerializeToUtf8Bytes(JsonSerializer.Serialize(First)).Length - 2, secrets.GetSize(1));
        Assert.AreEqual("""{"password":{"$secret":1}}""", StoredRevision.Parse(File.ReadAllBytes(GroupFile), Clock, Clock).Values.ToJsonString());

        // Neither the description for the log nor a file with settings has the text.
        Assert.AreEqual("password", new NewSecret("password", Zone, First).ToString());
        Assert.DoesNotContain("first-7c1e", secrets.ToString()!);
        Assert.IsTrue(HasText("first-7c1e", "secrets"));
        Assert.IsFalse(HasText("first-7c1e", "settings"));

        // Each group has a file of its own.
        Assert.IsEmpty(store.LoadSecrets(Clock, Display, Image).Numbers);
        Assert.IsEmpty(store.LoadSecrets("sample.zone", "sample.zone", Image).Numbers);
    }

    [TestMethod]
    public void OnlyTheOwner_CanReadTheFiles()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows has no such modes.");
            return;
        }

        Save(CreateStore(), 1, First);
        const UnixFileMode ReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.AreEqual(ReadWrite, File.GetUnixFileMode(SecretsFile));
        foreach (string folder in (string[])["secrets", $"secrets/{Clock}"]) Assert.AreEqual(ReadWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(State, folder)), folder);
    }

    [TestMethod]
    public void AfterAPowerCutAtAnyPlace_TheGroupHasItsPassword()
    {
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        var cuts = new List<(SettingsSaveStep Step, string Folder)>();
        _onStep = step =>
        {
            string copy = Path.Combine(_folder, $"cut-{cuts.Count}");
            Copy(State, Path.Combine(copy, "state"));
            cuts.Add((step, copy));
        };
        Save(store, 2, Second);
        _onStep = null;
        CollectionAssert.AreEqual((SettingsSaveStep[])[SettingsSaveStep.Folders, SettingsSaveStep.Secrets, SettingsSaveStep.Archive, SettingsSaveStep.Write, SettingsSaveStep.Written, SettingsSaveStep.Forget, SettingsSaveStep.Prune],
            cuts.Select(static cut => cut.Step).ToArray());

        foreach ((SettingsSaveStep step, string folder) in cuts)
        {
            bool isNew = step >= SettingsSaveStep.Written;
            store = CreateStore(folder);
            Assert.AreEqual(isNew ? 2 : 1, SecretReference.GetNumber(store.Load(Clock, Clock, Image).Current!.Values["password"]), $"{step}");
            Assert.AreEqual(isNew ? Second : First, ReadText(store, isNew ? 2 : 1), $"{step}");

            // The next start of the service deletes the other one.
            store.CollectSecrets(Clock, Clock);
            Assert.AreEqual(isNew ? "2" : "1", string.Join(' ', store.LoadSecrets(Clock, Clock, Image).Numbers), $"{step}");
            Assert.AreEqual(!isNew, HasText("first-7c1e", "", folder), $"{step}");
            Assert.AreEqual(isNew, HasText(Second, "", folder), $"{step}");
        }
        Assert.IsFalse(HasText("first-7c1e", ""));
    }

    [TestMethod]
    [DataRow((int)SettingsSaveStep.Secrets)]
    [DataRow((int)SettingsSaveStep.Archive)]
    [DataRow((int)SettingsSaveStep.Write)]
    public void AFailedSave_KeepsThePasswordThatCounts_AndItsNumberIsNotUsedAgain(int number)
    {
        var step = (SettingsSaveStep)number;
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        Fail(step);
        Assert.ThrowsExactly<IOException>(() => Save(store, 2, Second));
        _onStep = null;
        Assert.AreEqual(First, ReadText(store, 1));

        store.CollectSecrets(Clock, Clock);
        StoredSecrets secrets = store.LoadSecrets(Clock, Clock, Image);
        Assert.AreEqual("1", string.Join(' ', secrets.Numbers));
        Assert.AreEqual(step == SettingsSaveStep.Secrets ? 1 : 2, secrets.Last);
        Assert.IsFalse(HasText(Second, ""));
        Save(store, secrets.Last + 1, Third);
        Assert.AreEqual(Third, ReadText(store, secrets.Last + 1));
        Assert.IsFalse(HasText("first-7c1e", ""));
    }

    [TestMethod]
    public void WhileTheDiskDoesNotConfirm_BothPasswordsStay()
    {
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        Fail(SettingsSaveStep.Written, SettingsSaveStep.Flush);
        Assert.IsNotNull(Save(store, 2, Second).Notice);
        _onStep = null;

        // A power cut can bring back the version with the first one.
        store.CollectSecrets(Clock, Clock);
        Assert.AreEqual("1 2", string.Join(' ', store.LoadSecrets(Clock, Clock, Image).Numbers));

        // A new System does not know that. It asks the disk before it deletes anything.
        Fail(SettingsSaveStep.Flush);
        CreateStore().CollectSecrets(Clock, Clock);
        Assert.AreEqual("1 2", string.Join(' ', store.LoadSecrets(Clock, Clock, Image).Numbers));
        _onStep = null;
        CreateStore().CollectSecrets(Clock, Clock);
        Assert.AreEqual("2", string.Join(' ', store.LoadSecrets(Clock, Clock, Image).Numbers));
        Assert.IsFalse(HasText("first-7c1e", ""));
    }

    [TestMethod]
    public void AFailureToDeleteAnOldPassword_ChangesNothing_AndTheNextStartDeletesIt()
    {
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        Fail(SettingsSaveStep.Forget);
        Assert.IsNull(Save(store, 2, Second).Notice);
        _onStep = null;
        Assert.IsTrue(HasText("first-7c1e", "secrets"));
        CreateStore().CollectSecrets(Clock, Clock);
        Assert.IsFalse(HasText("first-7c1e", ""));
        Assert.AreEqual(Second, ReadText(store, 2));
    }

    [TestMethod]
    public void WhatAPowerCutLeavesOfTheFirstPassword_GoesAway()
    {
        SettingsStore store = CreateStore();
        Directory.CreateDirectory(Path.GetDirectoryName(SecretsFile)!);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(SecretsFile)!, ".main.json.tmp.0123"), First);
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(SecretsFile)!, ".display.json.tmp.0123"), Second);
        store.CollectSecrets(Clock, Clock);
        Assert.IsFalse(HasText("first-7c1e", ""));
        Assert.IsTrue(HasText(Second, "secrets"));
        Assert.IsEmpty(store.LoadSecrets(Clock, Clock, Image).Numbers);
    }

    [TestMethod]
    public void APasswordThatIsRemoved_LeavesItsNumber()
    {
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        store.Save(Clock, Clock, Image, [], new SettingsAuthor("test"), []);
        Assert.IsFalse(HasText("first-7c1e", ""));
        StoredSecrets secrets = CreateStore().LoadSecrets(Clock, Clock, Image);
        Assert.IsEmpty(secrets.Numbers);
        Assert.AreEqual(1, secrets.Last);

        // The earlier version still names it, so another password must never get its number.
        Assert.ThrowsExactly<InvalidDataException>(() => Save(store, 1, Second));
        Save(store, 2, Second);
        Assert.AreEqual("System does not have this password any more. Set it again.", FindProblem(store.LoadSecrets(Clock, Clock, Image), 1, "password", Zone));
    }

    [TestMethod]
    public void PasswordsThatTheGroupStillNames_StayWithANewOne()
    {
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        store.Save(Clock, Clock, Image, Parse("""{ "password": { "$secret": 1 }, "of-a-newer-version": [{ "key": { "$secret": 3 } }] }"""), new SettingsAuthor("test"), [],
            secrets: new Dictionary<int, NewSecret> { [3] = new("of-a-newer-version", "{}", Third) });
        Assert.AreEqual("1 3", string.Join(' ', store.LoadSecrets(Clock, Clock, Image).Numbers));

        // Also when a change has nothing to do with them, and when this version of the service does not know the setting.
        store.Save(Clock, Clock, Image, Parse("""{ "password": { "$secret": 1 }, "greeting": "x", "of-a-newer-version": [{ "key": { "$secret": 3 } }] }"""), new SettingsAuthor("test"), []);
        store.CollectSecrets(Clock, Clock);
        Assert.AreEqual((First, Third), (ReadText(store, 1), ReadText(store, 3)));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("null")]
    [DataRow("{}")]
    [DataRow("""{ "format": 1 }""")]
    [DataRow("""{ "format": 1, "service": "sample.zone", "group": "sample.clock", "owner": "image", "last": 1, "secrets": {} }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock.display", "owner": "image", "last": 1, "secrets": {} }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock", "owner": "image", "last": 0, "secrets": {} }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock", "owner": "image", "last": 1, "secrets": { "2": { "path": "password", "belongsTo": {}, "text": "first-7c1e" } } }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock", "owner": "image", "last": 1, "secrets": { "1": { "path": "password", "belongsTo": {}, "text": 7 } } }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock", "owner": "image", "last": 1, "secrets": { "1": { "path": "password", "text": "first-7c1e" } } }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock", "owner": "image", "last": 1, "secrets": { "1": "first-7c1e" } }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock", "owner": "image", "last": 1, "secrets": { "1": { "path": "password", "belongsTo": {}, "text": "a" }, "1": { "path": "password", "belongsTo": {}, "text": "b" } } }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock", "owner": "image", "last": 1, "secrets": { "1": { "path": "password", "belongsTo": {}, "text": "first-7c1e" }, "01": { "path": "password", "belongsTo": {}, "text": "second" } } }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock", "owner": "image", "last": 1, "secrets": { "1": { "path": "password", "belongsTo": {}, "text": "\ud800first-7c1e" } } }""")]
    [DataRow("""{ "format": 1, "service": "sample.clock", "group": "sample.clock", "owner": "image", "last": 1, "secrets": { "1": { "path": "password", "belongsTo": {}, "text": "" } } }""")]
    [DataRow("too long")]
    public void ADamagedFile_LosesItsPasswords_AndNothingElse(string content)
    {
        SettingsStore store = CreateStore();
        Save(store, 7, First);
        if (content == "too long") content = new string(' ', SettingsStore.MaxSecretsLength + 1);
        File.WriteAllText(SecretsFile, content);

        StoredSecrets secrets = CreateStore().LoadSecrets(Clock, Clock, Image);
        Assert.IsEmpty(secrets.Numbers);
        Assert.AreEqual(7, secrets.Last, "The number is in the file with the settings too.");
        Assert.StartsWith("The file with the passwords cannot be used, so they are lost: It ", secrets.Problem);
        Assert.DoesNotContain("7c1e", secrets.Problem!);
        Assert.AreEqual(secrets.Problem, FindProblem(secrets, 7, "password", Zone));
        Assert.IsNull(store.Load(Clock, Clock, Image).Problem);

        // Nothing deletes it before somebody sets a password again.
        store.CollectSecrets(Clock, Clock);
        Assert.AreEqual(content, File.ReadAllText(SecretsFile));
        Assert.ThrowsExactly<InvalidDataException>(() => Save(store, 7, Second));
        Save(store, 8, Second);
        Assert.IsNull(store.LoadSecrets(Clock, Clock, Image).Problem);
        Assert.AreEqual(Second, ReadText(store, 8));
        Assert.IsFalse(HasText("7c1e", ""));
    }

    [TestMethod]
    public void AMissingFile_LosesItsPasswords()
    {
        SettingsStore store = CreateStore();
        Save(store, 7, First);
        Save(store, 8, Second);
        store.Save(Clock, Clock, Image, [], new SettingsAuthor("test"), []);
        Directory.Delete(Path.Combine(State, "secrets"), recursive: true);

        // The earlier versions have the highest number.
        StoredSecrets secrets = store.LoadSecrets(Clock, Clock, Image);
        Assert.AreEqual((8, null), (secrets.Last, secrets.Problem));
        Assert.AreEqual("System does not have this password any more. Set it again.", FindProblem(secrets, 8, "password", Zone));
        Assert.IsNull(ReadText(store, 8));
        store.CollectSecrets(Clock, Clock);
    }

    [TestMethod]
    public void AFileOfANewerFormat_IsNeverReplaced()
    {
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        const string newer = """{ "format": 2, "sealed": "first-7c1e" }""";
        File.WriteAllText(SecretsFile, newer);
        Assert.AreEqual("This version of Melody cannot use the passwords of this machine: It has the format 2, and this version of Melody reads the format 1.", store.LoadSecrets(Clock, Clock, Image).Problem);
        Assert.Throws<IOException>(() => Save(store, 2, Second));
        Assert.AreEqual(1, store.Load(Clock, Clock, Image).Current!.Revision);

        // Another setting can still change. The passwords stay for the newer version.
        store.Save(Clock, Clock, Image, Parse("""{ "greeting": "x" }"""), new SettingsAuthor("test"), []);
        store.CollectSecrets(Clock, Clock);
        Assert.AreEqual(newer, File.ReadAllText(SecretsFile));
    }

    [TestMethod]
    public void AnotherOwner_GetsNoPassword()
    {
        const string Other = "nuget.org/Another";
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        StoredSecrets secrets = store.LoadSecrets(Clock, Clock, Other);
        Assert.IsEmpty(secrets.Numbers);
        Assert.AreEqual("The passwords that this machine has under this name belong to a service from 'image'.", secrets.Problem);
        Assert.IsNull(ReadText(store, 1, owner: Other));

        // They stay as long as the file with the settings is that of the first owner. The first change by the new owner replaces both.
        store.CollectSecrets(Clock, Clock);
        Assert.AreEqual(First, ReadText(store, 1));
        store.Save(Clock, Clock, Other, [], new SettingsAuthor("test"), []);
        Assert.IsFalse(HasText("first-7c1e", ""));
    }

    [TestMethod]
    public void WhileTheSettingsAreDamaged_NoPasswordGoes()
    {
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        foreach (string content in (string[])["{", """{ "format": 2 }"""])
        {
            File.WriteAllText(GroupFile, content);
            store.CollectSecrets(Clock, Clock);
            Assert.AreEqual(First, ReadText(store, 1));
        }
        File.Delete(GroupFile);
        Assert.IsNull(store.Load(Clock, Clock, Image).Problem, "Only the version 0 is left, so nothing was ever saved.");
        store.CollectSecrets(Clock, Clock);
        Assert.IsFalse(HasText("first-7c1e", ""));
    }

    [TestMethod]
    public void ALink_IsNotFollowed()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("A link needs a right on Windows.");
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        string other = Path.Combine(_folder, "other.json");
        File.Move(SecretsFile, other);
        File.CreateSymbolicLink(SecretsFile, other);
        Assert.IsNotNull(store.LoadSecrets(Clock, Clock, Image).Problem);
        Assert.IsNull(ReadText(store, 1));

        string folder = Path.GetDirectoryName(SecretsFile)!, moved = Path.Combine(_folder, "moved");
        Directory.Move(folder, moved);
        Directory.CreateSymbolicLink(folder, moved);
        StoredSecrets secrets = store.LoadSecrets(Clock, Clock, Image);
        Assert.IsNotNull(secrets.Problem);
        Assert.IsEmpty(secrets.Numbers);
        Assert.Throws<Exception>(() => Save(store, 2, Second));
        Assert.IsFalse(HasText(Second, ""));
    }

    [TestMethod]
    public void Delete_TakesThePasswordsFirst()
    {
        SettingsStore store = CreateStore();
        Save(store, 1, First);
        store.Save("sample.zone", "sample.zone", Image, Parse("""{ "password": { "$secret": 1 } }"""), new SettingsAuthor("test"), [], secrets: new Dictionary<int, NewSecret> { [1] = new("password", "{}", Second) });
        Directory.CreateDirectory(Path.Combine(State, "secrets", ".deleting-sample.gone-0123"));
        File.WriteAllText(Path.Combine(State, "secrets", ".deleting-sample.gone-0123", "main.json"), Third);
        Assert.IsTrue(store.Delete(Clock));
        Assert.IsFalse(HasText("first-7c1e", ""));
        Assert.IsFalse(HasText(Third, ""));
        Assert.AreEqual(Second, ReadText(store, 1, "sample.zone"));
        Assert.AreEqual(0, store.LoadSecrets(Clock, Clock, Image).Last);

        // What a power cut has left of the passwords goes at the next attempt.
        Directory.CreateDirectory(Path.GetDirectoryName(SecretsFile)!);
        File.WriteAllText(SecretsFile, First);
        Assert.IsFalse(store.Delete(Clock));
        Assert.IsFalse(HasText("first-7c1e", ""));
    }

    private SettingsStore CreateStore(string? folder = null) => new(Path.Combine(folder ?? _folder, "state", "settings"), TimeProvider.System, step => _onStep?.Invoke(step));

    private void Fail(params SettingsSaveStep[] steps) => _onStep = step =>
    {
        if (steps.Contains(step)) throw new IOException($"The test lets {step} fail.");
    };

    private static SavedSettings Save(SettingsStore store, int number, string text) => store.Save(Clock, Clock, Image, new JsonObject { ["password"] = SecretReference.Create(number) }, new SettingsAuthor("test"), [],
        secrets: new Dictionary<int, NewSecret> { [number] = new("password", Zone, text) });

    private static string? ReadText(SettingsStore store, int number, string group = Clock, string owner = Image)
    {
        var texts = new Dictionary<int, string>();
        CollectionAssert.AreEquivalent(store.LoadSecrets(group, group, owner, texts).Numbers.ToArray(), texts.Keys);
        return texts.GetValueOrDefault(number);
    }

    /// <summary>Asks for a password that belongs to a zone.</summary>
    private static string? FindProblem(StoredSecrets secrets, int number, string path, string zone)
    {
        JsonObject record = Parse(zone);
        SettingNode type = s_schema.Root;
        record["password"] = SecretReference.Create(number);
        return secrets.FindProblem(new SecretPlace(path, type.Find("password")!, type, record));
    }

    private static JsonObject Parse(string json) => JsonNode.Parse(json)!.AsObject();

    private bool HasText(string text, string below, string? folder = null) =>
        Directory.EnumerateFiles(Path.Combine(folder ?? State, below), "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Any(file => File.ReadAllBytes(file).AsSpan().IndexOf(Encoding.UTF8.GetBytes(text)) >= 0);

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (string folder in Directory.GetDirectories(from)) Copy(folder, Path.Combine(to, Path.GetFileName(folder)));
    }
}
