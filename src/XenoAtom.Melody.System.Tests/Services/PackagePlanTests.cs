// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Which installed packages run beside the image, with which rights, and why the others do not.</summary>
[TestClass]
public sealed class PackagePlanTests
{
    private const string Owner = "nuget.org/XenoAtom";
    private const string UseLog = """ "use": { "contracts": [{ "contract": "sample.log", "version": "1.0" }] }""";

    private readonly Dictionary<string, ServiceManifest> _manifests = new(StringComparer.Ordinal);

    [TestMethod]
    public void Package_RunsBesideTheImage_WithWhatItAsksFor()
    {
        PackageEntry zone = Add("sample.zone", """
            "start": "boot",
            "provides": [{ "contract": "sample.zone", "version": "1.0", "hash": "" }],
            "use": { "contracts": [{ "contract": "sample.log", "version": "1.0", "permissions": ["read", "tail"] }], "state": true }
            """, accepted: ["sample.log/read"]);
        DeploymentPlan image = CreateImage();
        PackagePlan plan = Create(image, zone);

        Assert.IsEmpty(plan.LeftOut);
        Assert.IsNull(plan.Installed.FindProblem());
        ServiceEntry service = plan.Installed.Plan.Find("sample.zone")!;
        Assert.AreEqual("/state/packages/sample.zone/app", service.Path);
        CollectionAssert.Contains(plan.Installed.Plan.Targets["full"].Services, "sample.zone", "A package belongs to the default target.");
        CollectionAssert.DoesNotContain(plan.Installed.Plan.Targets["base"].Services, "sample.zone");
        ServiceRule rule = plan.Installed.Policy.Find("sample.zone")!;
        Assert.AreEqual((zone.User, Owner), (rule.Uid, rule.Signer));
        CollectionAssert.AreEqual(new[] { "sample.log/read" }, rule.Contracts, "The permission of the level Normal comes with the contract.");
        ServiceRights rights = ServiceRights.Compute(plan.Installed.Plan, service.Manifest, rule);
        CollectionAssert.AreEqual(new[] { "read", "tail" }, rights.Contracts.Single().Permissions);
        CollectionAssert.AreEqual(new[] { "sample.log", "sample.log/read", "sample.log/tail", "state" }, plan.Rights["sample.zone"].Select(static right => right.Name).ToArray());
        Assert.AreSame(image.Plan.Find("sample.clock"), plan.Installed.Plan.Find("sample.clock"), "A service of the image stays the same, so that a new set does not restart it.");
    }

    [TestMethod]
    public void App_BelongsToNoTarget()
    {
        PackageEntry notes = Add("sample.notes", """ "kind": "app" """);
        PackagePlan plan = Create(CreateImage(), notes);

        Assert.IsEmpty(plan.LeftOut);
        Assert.AreEqual(ServiceKind.App, plan.Installed.Plan.Find("sample.notes")!.Manifest.Kind);
        Assert.IsFalse(plan.Installed.Plan.Targets.Values.Any(static target => target.Services.Contains("sample.notes")), "It starts when somebody asks for it.");
    }

    [TestMethod]
    public void RightThatNobodyHasAccepted_LeavesThePackageOut()
    {
        PackageEntry zone = Add("sample.zone", """ "use": { "contracts": [{ "contract": "sample.log", "version": "1.0", "permissions": ["read"] }], "network": { "listen": [7000] } }""", accepted: ["sample.log/read"]);
        PackageEntry other = Add("sample.other");
        PackagePlan plan = Create(CreateImage(), zone, other);

        Assert.AreEqual("sample.zone", plan.LeftOut.Single().Id);
        Assert.AreEqual("PLAN010: sample.zone 1.0.0 asks for listen:7000 (Sensitive: Other machines can connect to the port 7000), which nobody has accepted. Install it again and accept it: --accept listen:7000.", plan.LeftOut[0].Reason);
        Assert.IsNull(plan.Installed.Plan.Find("sample.zone"));
        Assert.IsNotNull(plan.Installed.Plan.Find("sample.other"), "The other packages run.");
        Assert.IsTrue(plan.Rights.ContainsKey("sample.zone"), "What it asks for can still be shown.");

        // The check of an installation does not stop there, and finds the other mistakes.
        Assert.IsEmpty(PackagePlan.Create(CreateImage(), Set(zone, other), Read, isStrict: false, assumeAccepted: "sample.zone").LeftOut);
    }

    [TestMethod]
    public void AcceptedLimit_IncludesTheLowerOnes()
    {
        PackageEntry zone = Add("sample.zone", """ "limits": { "memoryMiB": 300 }""", accepted: ["memory:512"]);
        Assert.IsEmpty(Create(CreateImage(), zone).LeftOut);
        PackageEntry more = Add("sample.zone", """ "limits": { "memoryMiB": 600 }""", accepted: ["memory:512"]);
        StringAssert.StartsWith(Create(CreateImage(), more).LeftOut.Single().Reason, "PLAN010: sample.zone 1.0.0 asks for memory:600 (Sensitive");
    }

    [TestMethod]
    [DataRow(PermissionLevel.Normal, """ "use": { "network": { "listen": [7000] } }""", "listen:7000", "PLAN011: sample.zone 1.0.0 asks for listen:7000 (Sensitive: Other machines can connect to the port 7000), and this image trusts nuget.org/XenoAtom only with Normal.")]
    [DataRow(PermissionLevel.Sensitive, """ "use": { "kernel": ["set-time"] }""", "kernel:set-time", "PLAN011: sample.zone 1.0.0 asks for kernel:set-time (Restricted: Sets the clock of the machine), and this image trusts nuget.org/XenoAtom only with Sensitive.")]
    [DataRow(PermissionLevel.Restricted, """ "use": { "contracts": [{ "contract": "melody.deploy", "version": "1.0", "permissions": ["deploy"] }] }""", "melody.deploy/deploy", "PLAN011: sample.zone 1.0.0 asks for melody.deploy/deploy (Development: Calls the methods of melody.system that need the permission 'deploy'), and this image trusts nuget.org/XenoAtom only with Restricted.")]
    public void RightAboveTheTrustOfTheOwner_LeavesThePackageOut(PermissionLevel trust, string content, string right, string expected)
    {
        // Also when a person has accepted it, and also in a development image.
        PackageEntry zone = Add("sample.zone", content, accepted: [right]);
        Assert.AreEqual(expected, Create(CreateImage(isDevelopment: true, trust), zone).LeftOut.Single().Reason);
    }

    [TestMethod]
    public void SourceThatTheImageDoesNotTrust_LeavesThePackageOut()
    {
        Assert.AreEqual("PLAN011: sample.zone 1.0.0 comes from nuget.org/Stranger, which this image does not trust. Another owner needs [assembly: TrustedOwner(\"<name>\", <level>)] in the project of the image.",
            Create(CreateImage(), Add("sample.zone", source: "nuget.org/Stranger")).LeftOut.Single().Reason);
        Assert.AreEqual("PLAN011: sample.zone 1.0.0 comes from the paired PC, which only a development image trusts.", Create(CreateImage(), Add("sample.zone", source: PackageSource.Pc)).LeftOut.Single().Reason);
        Assert.AreEqual("PLAN011: sample.zone 1.0.0 comes from the paired PC, and the machine has started with melody.strict=1, so it trusts what a release image does.",
            PackagePlan.Create(CreateImage(isDevelopment: true), Set(Add("sample.zone", source: PackageSource.Pc)), Read, isStrict: true, assumeAccepted: null).LeftOut.Single().Reason);

        // The PC of a development image can give a package the rights of a developer.
        PackageEntry all = Add("sample.zone", """ "use": { "contracts": [{ "contract": "melody.deploy", "version": "1.0", "permissions": ["deploy"] }], "kernel": ["set-time"] }""", source: PackageSource.Pc, accepted: ["melody.deploy/deploy", "kernel:set-time"]);
        PackagePlan plan = Create(CreateImage(isDevelopment: true), all);
        Assert.IsEmpty(plan.LeftOut);
        Assert.AreEqual(PackageSource.Pc, plan.Installed.Policy.Find("sample.zone")!.Signer);
    }

    [TestMethod]
    public void PackageThatNeedsAMissingContract_IsLeftOut_WithThoseThatNeedIt()
    {
        PackageEntry first = Add("sample.first", """
            "provides": [{ "contract": "sample.first", "version": "1.0", "hash": "" }],
            "use": { "contracts": [{ "contract": "sample.gone", "version": "1.0" }] }
            """);
        PackageEntry second = Add("sample.second", """ "use": { "contracts": [{ "contract": "sample.first", "version": "1.0" }] }""");
        PackageEntry optional = Add("sample.third", """ "use": { "contracts": [{ "contract": "sample.first", "version": "1.0", "optional": true }] }""");
        PackagePlan plan = Create(CreateImage(), first, second, optional);

        CollectionAssert.AreEqual(new[] { "sample.first", "sample.second" }, plan.LeftOut.Select(static package => package.Id).ToArray());
        Assert.AreEqual("PLAN001: sample.first uses sample.gone 1.0, and no service offers it. Install a package that offers it first, or a version of sample.first that does not need it.", plan.LeftOut[0].Reason);
        Assert.AreEqual("PLAN001: sample.second uses sample.first 1.0, and no service offers it. Install a package that offers it first, or a version of sample.second that does not need it.", plan.LeftOut[1].Reason);
        Assert.IsNotNull(plan.Installed.Plan.Find("sample.third"), "An optional contract is not needed.");
        Assert.IsEmpty(plan.Installed.Policy.Find("sample.third")!.Contracts, "Nothing is granted of a contract that nobody offers.");
        Assert.IsNull(plan.Installed.FindProblem());
    }

    [TestMethod]
    public void PackageThatOffersAContractOfTheImage_IsLeftOut()
    {
        PackageEntry zone = Add("sample.zone", """ "provides": [{ "contract": "sample.log", "version": "1.0", "hash": "" }]""");
        Assert.AreEqual("PLAN002: sample.log and sample.zone offer the same contract sample.log 1.", Create(CreateImage(), zone).LeftOut.Single().Reason);
    }

    [TestMethod]
    public void NewerPackage_ReplacesTheServiceOfTheImage_WithItsUserAndItsSettings()
    {
        PackageEntry clock = Add("sample.clock", $"{UseLog}, {TestSettings.Manifest("sample.clock", $"{TestSettings.Zone}, {TestSettings.Place}")}", version: "1.1.0", accepted: ["replace:sample.clock"]);
        DeploymentPlan image = CreateImage();
        PackagePlan plan = Create(image, clock);

        Assert.IsEmpty(plan.LeftOut);
        Assert.IsNull(plan.Installed.FindProblem());
        Assert.AreEqual("1.1.0", plan.Installed.Plan.Find("sample.clock")!.Manifest.Version);
        Assert.AreEqual("""{"zone":"Europe/Paris"}""", plan.Installed.Plan.Find("sample.clock")!.Settings["sample.clock"].ToString());
        Assert.AreEqual(910, plan.Installed.Policy.Find("sample.clock")!.Uid, "Its data belongs to the user of the image.");
        Assert.AreEqual(1, plan.Installed.Plan.Targets["full"].Services.Count(static id => id == "sample.clock"));
        Assert.AreEqual(PermissionLevel.Restricted, plan.Rights["sample.clock"].Single(static right => right.Name == "replace:sample.clock").Level);
    }

    /// <summary>The settings of the image would go away without a word, or a change of them would need less care.</summary>
    [TestMethod]
    public void NewerPackage_ThatBreaksTheSettingsOfTheImage_IsLeftOut()
    {
        AssertLeftOut(TestSettings.Manifest("sample.clock", TestSettings.Place), "PLAN008: The value of the image for 'zone' of sample.clock is not possible. There is no such setting.");
        AssertLeftOut("\"sets\": []", "PLAN008: The image sets values of sample.clock, and sample.clock 1.1.0 has no settings with this name.");
        AssertLeftOut(TestSettings.Manifest("sample.clock", TestSettings.Zone), "PLAN008: A change of the settings sample.clock has the risk LosesScreen in the installed version, and None in sample.clock 1.1.0. Another version keeps the risk.", SettingRisk.LosesScreen);

        void AssertLeftOut(string settings, string reason, SettingRisk risk = SettingRisk.None)
        {
            PackagePlan plan = Create(CreateImage(clockRisk: risk), Add("sample.clock", $"{UseLog}, {settings}", version: "1.1.0", accepted: ["replace:sample.clock"]));
            Assert.AreEqual(reason, plan.LeftOut.Single().Reason);
            Assert.AreEqual("1.0.0", plan.Installed.Plan.Find("sample.clock")!.Manifest.Version);
        }
    }

    [TestMethod]
    public void PackageWithSettingsOfAServiceOfTheImage_IsLeftOut()
    {
        DeploymentPlan image = CreateImage();
        ServiceEntry clock = image.Plan.Find("sample.clock")!;
        ServiceManifest both = clock.Manifest with { Settings = new(clock.Manifest.Settings) { ["sample.clock.night"] = TestSettings.Json(TestSettings.Schema("sample.clock.night", TestSettings.Zone)) } };
        image = image with { Plan = image.Plan with { Services = [.. image.Plan.Services.Select(service => service == clock ? service with { Manifest = both } : service)] } };

        PackagePlan plan = Create(image, Add("sample.clock.night", TestSettings.Manifest("sample.clock.night", TestSettings.Zone)));
        Assert.AreEqual("PLAN002: sample.clock and sample.clock.night have the same settings sample.clock.night.", plan.LeftOut.Single().Reason);
    }

    [TestMethod]
    [DataRow("sample.clock", "1.0.0", "PLAN012: The image has sample.clock 1.0.0, which is not older than the package 1.0.0, so the one of the image runs. Install a newer version, or remove the package.")]
    [DataRow("sample.clock", "0.9.0", "PLAN012: The image has sample.clock 1.0.0, which is not older than the package 0.9.0, so the one of the image runs. Install a newer version, or remove the package.")]
    [DataRow("sample.log", "2.0.0", "PLAN012: No package can replace sample.log, because the target base requires it, and System ends when it fails. A new image brings another version of it.")]
    [DataRow("melody.update", "2.0.0", "PLAN012: No package can replace melody.update: without it, nobody could take the package back, or the PC could not reach the machine. A new image brings another version of it.")]
    [DataRow("melody.network", "2.0.0", "PLAN012: No package can replace melody.network: without it, nobody could take the package back, or the PC could not reach the machine. A new image brings another version of it.")]
    public void ServiceOfTheImage_KeepsItsPlace(string id, string version, string expected) =>
        Assert.AreEqual(expected, Create(CreateImage(), Add(id, version: version, accepted: [$"replace:{id}"])).LeftOut.Single().Reason);

    [TestMethod]
    [DataRow(""" "use": { "contracts": [{ "contract": "sample.time", "version": "1.0" }] }""")]
    [DataRow(""" "waitFor": ["time.ready"] """)]
    public void ServiceThatARequiredServiceNeeds_KeepsItsPlace(string logNeeds)
    {
        PackageEntry time = Add("sample.time", """ "provides": [{ "contract": "sample.time", "version": "1.0", "hash": "" }], "sets": ["time.ready"]""", version: "2.0.0", accepted: ["replace:sample.time"]);
        Assert.AreEqual("PLAN012: No package can replace sample.time, because sample.log needs it, which the target base requires, and System ends when that fails. A new image brings another version of it.",
            Create(CreateImage(logNeeds: logNeeds), time).LeftOut.Single().Reason);
    }

    [TestMethod]
    public void ReplacementThatBreaksTheImage_IsLeftOut()
    {
        // sample.clock of the image needs the contract of sample.time, which the new version no longer offers.
        PackageEntry time = Add("sample.time", version: "2.0.0", accepted: ["replace:sample.time"]);
        PackagePlan plan = Create(CreateImage(), time);
        Assert.AreEqual("PLAN012: The services of the image do not work with sample.time 2.0.0, which replaces the one of the image: PLAN001: sample.clock uses sample.time 1.0, and no service offers it.", plan.LeftOut.Single().Reason);
        Assert.AreEqual("1.0.0", plan.Installed.Plan.Find("sample.time")!.Manifest.Version);
    }

    [TestMethod]
    public void PackageThatAsksForTheContractOfPackages_IsLeftOut()
    {
        PackageEntry zone = Add("sample.zone", """ "use": { "contracts": [{ "contract": "melody.packages", "version": "1.0", "permissions": ["apply"] }] }""", accepted: ["melody.packages/apply"]);
        StringAssert.StartsWith(Create(CreateImage(), zone).LeftOut.Single().Reason, "PLAN012: sample.zone 1.0.0 asks for melody.packages, which System gives to melody.update alone");
    }

    /// <summary>Whoever may change settings also answers for a person when another program asks.</summary>
    [TestMethod]
    [DataRow(""" "use": { "contracts": [{ "contract": "melody.settings", "version": "1.0", "permissions": ["read", "change"] }] }""", "melody.settings/change", DisplayName = "Directly")]
    [DataRow(""" "use": { "allContracts": true }""", "all contracts, and so for melody.settings/change", DisplayName = "Through all contracts")]
    public void PackageThatAsksToChangeSettings_IsLeftOut(string use, string asked)
    {
        PackageEntry zone = Add("sample.zone", use, accepted: ["melody.settings", "melody.settings/read", "melody.settings/change", "*"]);
        StringAssert.StartsWith(Create(CreateImage(), zone).LeftOut.Single().Reason, $"PLAN012: sample.zone 1.0.0 asks for {asked}, which no package gets: it could answer for a person.");
    }

    /// <summary>Not a new one, and not one that takes the name of a service of the image, which would get what a person has typed for that one.</summary>
    [TestMethod]
    [DataRow("sample.zone", PackageSource.Pc)]
    [DataRow("sample.zone", Owner)]
    [DataRow("sample.clock", Owner)]
    public void PackageWithAPassword_IsLeftOut(string id, string source)
    {
        PackageEntry package = Add(id, $"{UseLog}, {TestSettings.Manifest(id, $"{TestSettings.Zone}, {TestSettings.Password}")}", version: "1.1.0", source, accepted: ["replace:sample.clock"]);
        PackagePlan plan = Create(CreateImage(isDevelopment: true), package);
        Assert.AreEqual($"PLAN012: {id} 1.1.0 has a password among its settings. Only a service of the image can get one, and no package can, whatever its name is.", plan.LeftOut.Single().Reason);
        Assert.IsEmpty(plan.Installed.FindErrors());
    }

    [TestMethod]
    public void PackageThatAsksAPersonForAChange_IsPossible()
    {
        const string Use = """ "use": { "contracts": [{ "contract": "melody.settings", "version": "1.0", "permissions": ["read", "propose"] }] }""";
        StringAssert.Contains(Create(CreateImage(), Add("sample.zone", Use)).LeftOut.Single().Reason, "melody.settings/propose");
        Assert.IsEmpty(Create(CreateImage(), Add("sample.zone", Use, accepted: ["melody.settings/read", "melody.settings/propose"])).LeftOut);
    }

    [TestMethod]
    public void PackageWithTheNameOfTheSettingsPage_IsLeftOut() =>
        StringAssert.StartsWith(Create(CreateImage(), Add("melody.settings-page", accepted: ["provide:melody.settings-page"])).LeftOut.Single().Reason, "PLAN012: No package can be melody.settings-page: it answers for a person");

    [TestMethod]
    public void PackageThatOffersAContractOfTheImageInAnotherWay_IsLeftOut()
    {
        // sample.log can use sample.extra 1.2 when somebody offers it, and the image does not.
        DeploymentPlan image = CreateImage(logNeeds: """ "use": { "contracts": [{ "contract": "sample.extra", "version": "1.2", "optional": true }] }""");
        PackageEntry extra = Add("sample.extra", """ "provides": [{ "contract": "sample.extra", "version": "1.0", "hash": "" }]""");
        PackagePlan plan = Create(image, extra);
        StringAssert.StartsWith(plan.LeftOut.Single().Reason, "PLAN012: The services of the image do not work with sample.extra 1.0.0, which offers a contract that they use: PLAN005: sample.log needs sample.extra 1.2");
        Assert.IsEmpty(plan.Installed.FindErrors());
        Assert.IsNull(plan.Installed.Plan.Find("sample.extra"));
    }

    [TestMethod]
    public void PackageWithTheNameOfADoor_IsLeftOut_AlsoWhereTheImageHasNone()
    {
        PackageEntry door = Add("melody.devlink", accepted: ["provide:melody.devlink"]);
        PackageEntry contract = Add("sample.door", """ "provides": [{ "contract": "melody.devlink", "version": "1.0", "hash": "" }]""", accepted: ["provide:melody.devlink"]);
        PackagePlan plan = Create(CreateImage(), door, contract);
        Assert.AreEqual(2, plan.LeftOut.Length);
        StringAssert.StartsWith(plan.LeftOut[0].Reason, "PLAN012: No package can be melody.devlink: only an image brings the service that installs packages, and those through which the PC reaches the machine.");
        StringAssert.StartsWith(plan.LeftOut[1].Reason, "PLAN012: No package can offer melody.devlink: only an image brings the service that installs packages, and those through which the PC reaches the machine.");
    }

    [TestMethod]
    public void FilesThatCannotBeRead_LeaveThePackageOut()
    {
        PackageEntry zone = new("sample.zone", "1.0.0", new string('a', 64), PackageEntry.FirstUser, Owner, []);
        PackagePlan plan = Create(CreateImage(), zone);
        StringAssert.StartsWith(plan.LeftOut.Single().Reason, "PLAN012: The files of sample.zone 1.0.0 on the disk cannot be used: ");
        StringAssert.EndsWith(plan.LeftOut[0].Reason, " Install it again.");
    }

    [TestMethod]
    public void ReadFiles_FindsTheManifestAndTheProgram()
    {
        string root = Directory.CreateTempSubdirectory("melody-packages-").FullName;
        try
        {
            PackageEntry entry = new("sample.zone", "1.0.0", new string('b', 64), PackageEntry.FirstUser, Owner, []);
            string folder = Path.Combine(root, PackageLayout.GetFolder(entry));
            Directory.CreateDirectory(Path.Combine(folder, PackageLayout.AppFolder));
            File.WriteAllText(Path.Combine(folder, ServiceManifest.FileName), Manifest("sample.zone", "1.0.0", ""));
            Exception missing = Assert.Throws<Exception>(() => PackagePlan.ReadFiles(root, entry), "The program is missing.");
            Assert.IsTrue(missing is IOException or LinuxException, missing.ToString());

            File.WriteAllText(Path.Combine(folder, PackageLayout.AppFolder, "Test.dll"), "code");
            PackageFiles files = PackagePlan.ReadFiles(root, entry);
            Assert.AreEqual("sample.zone", files.Manifest.Id);
            Assert.AreEqual(Path.Combine(folder, PackageLayout.AppFolder).Replace('\\', '/'), files.AppFolder);

            File.WriteAllText(Path.Combine(folder, ServiceManifest.FileName), Manifest("sample.other", "1.0.0", ""));
            Assert.AreEqual("Its service.json is the one of sample.other 1.0.0.", Assert.ThrowsExactly<InvalidDataException>(() => PackagePlan.ReadFiles(root, entry)).Message);
            File.WriteAllText(Path.Combine(folder, ServiceManifest.FileName), new string(' ', ServiceManifest.MaxLength + 1));
            Assert.ThrowsExactly<InvalidDataException>(() => PackagePlan.ReadFiles(root, entry));

            if (OperatingSystem.IsLinux())
            {
                // melody.update owns these folders, and could point System to a file of another service.
                File.WriteAllText(Path.Combine(root, "secret.json"), Manifest("sample.zone", "1.0.0", ""));
                File.Delete(Path.Combine(folder, ServiceManifest.FileName));
                File.CreateSymbolicLink(Path.Combine(folder, ServiceManifest.FileName), Path.Combine(root, "secret.json"));
                Assert.AreEqual(LinuxError.TooManySymbolicLinks, Assert.ThrowsExactly<LinuxException>(() => PackagePlan.ReadFiles(root, entry)).Error);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void ReadCurrentSet_BelievesOnlyWhatItCanCheck()
    {
        string root = Directory.CreateTempSubdirectory("melody-packages-").FullName;
        try
        {
            Assert.AreSame(PackageSet.Empty, PackagePlan.ReadCurrentSet(root), "Nothing was ever installed.");
            string current = Path.Combine(root, PackageLayout.CurrentFile);
            File.WriteAllText(current, "0\n");
            Assert.AreSame(PackageSet.Empty, PackagePlan.ReadCurrentSet(root));

            PackageSet set = Set(new PackageEntry("sample.zone", "1.0.0", new string('b', 64), PackageEntry.FirstUser, Owner, []));
            Directory.CreateDirectory(Path.Combine(root, PackageLayout.SetsFolder));
            File.WriteAllBytes(Path.Combine(root, PackageLayout.GetSetPath(2)), set.ToJson());
            File.WriteAllText(current, "2\n");
            Assert.AreEqual("sample.zone", PackagePlan.ReadCurrentSet(root).Packages.Single().Id);

            File.WriteAllText(current, "3\n");
            Exception missing = Assert.Throws<Exception>(() => PackagePlan.ReadCurrentSet(root));
            Assert.IsTrue(missing is IOException or LinuxException, missing.ToString());
            File.Copy(Path.Combine(root, PackageLayout.GetSetPath(2)), Path.Combine(root, PackageLayout.GetSetPath(3)));
            StringAssert.EndsWith(Assert.ThrowsExactly<InvalidDataException>(() => PackagePlan.ReadCurrentSet(root)).Message, "has the set 2.");
            File.WriteAllText(current, "-1");
            Assert.ThrowsExactly<InvalidDataException>(() => PackagePlan.ReadCurrentSet(root));
            File.WriteAllText(current, new string('1', 40));
            Assert.ThrowsExactly<InvalidDataException>(() => PackagePlan.ReadCurrentSet(root));
            File.WriteAllText(current, "2");
            File.WriteAllBytes(Path.Combine(root, PackageLayout.GetSetPath(2)), [.. set.ToJson(), .. new byte[PackageSet.MaxLength]]);
            StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => PackagePlan.ReadCurrentSet(root)).Message, $"has more than {PackageSet.MaxLength} bytes");

            if (OperatingSystem.IsLinux())
            {
                // melody.update owns the folder, and could point System to a file of another service.
                File.Delete(Path.Combine(root, PackageLayout.GetSetPath(2)));
                File.CreateSymbolicLink(Path.Combine(root, PackageLayout.GetSetPath(2)), Path.Combine(root, PackageLayout.GetSetPath(3)));
                Assert.AreEqual(LinuxError.TooManySymbolicLinks, Assert.ThrowsExactly<LinuxException>(() => PackagePlan.ReadCurrentSet(root)).Error);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private PackagePlan Create(DeploymentPlan image, params PackageEntry[] packages) => PackagePlan.Create(image, Set(packages), Read, isStrict: false, assumeAccepted: null);

    private PackageFiles Read(PackageEntry entry) =>
        _manifests.TryGetValue(entry.Id, out ServiceManifest? manifest) ? new PackageFiles(manifest, $"/state/packages/{entry.Id}/app") : throw new FileNotFoundException("There is no service.json.");

    private static PackageSet Set(params PackageEntry[] packages) => new(PackageSet.KnownFormat, 2, 1, DateTimeOffset.UnixEpoch, "test", [.. packages.OrderBy(static package => package.Id, StringComparer.Ordinal)]);

    private PackageEntry Add(string id, string content = "", string version = "1.0.0", string source = Owner, string[]? accepted = null)
    {
        _manifests[id] = ServiceManifest.Parse(Encoding.UTF8.GetBytes(Manifest(id, version, content)));
        return new PackageEntry(id, version, new string('c', 64), PackageEntry.FirstUser + _manifests.Count, source, accepted ?? []);
    }

    private static string Manifest(string id, string version, string content)
    {
        string start = content.Contains("\"start\"", StringComparison.Ordinal) ? "" : "\"start\": \"demand\",";
        return $$"""{ "format": 2, "id": "{{id}}", "version": "{{version}}", "entry": "Test.dll", {{start}} {{content}} }""".Replace(", }", " }").Replace(",  }", " }");
    }

    private static DeploymentPlan CreateImage(bool isDevelopment = false, PermissionLevel trust = PermissionLevel.Restricted, string? logNeeds = null, SettingRisk clockRisk = SettingRisk.None)
    {
        var image = new ImageDeclaration
        {
            IsDevelopment = isDevelopment,
            Targets = [new ImageTarget("base", ["sample.log", "melody.network", "melody.update"]) { Required = ["sample.log"] }, new ImageTarget("full", ["sample.clock", "sample.time"]) { Includes = ["base"], IsDefault = true }],
            Grants =
            [
                new ServiceRule { Id = "sample.log", Uid = 901, Contracts = logNeeds is null ? [] : ["sample.time"] },
                new ServiceRule { Id = "melody.network", Uid = 905 },
                new ServiceRule { Id = "melody.update", Uid = 908 },
                new ServiceRule { Id = "sample.clock", Uid = 910, Contracts = ["sample.log", "sample.time"] },
                new ServiceRule { Id = "sample.time", Uid = 911 },
            ],
            Settings = [new ImageSetting("sample.clock", "zone", "Europe/Paris")],
            Trust = new ImageTrust { Owners = [new TrustedOwner("XenoAtom", trust)] },
        };
        BootPlanResult result = BootPlanBuilder.Build(image,
        [
            Entry("sample.log", """ "provides": [{ "contract": "sample.log", "version": "1.0", "hash": "", "permissions": { "read": "sensitive", "tail": "normal" } }]""" + (logNeeds is null ? "" : $", {logNeeds}")),
            Entry("melody.network"),
            Entry("melody.update"),
            Entry("sample.clock", $$""" "use": { "contracts": [{ "contract": "sample.log", "version": "1.0" }, { "contract": "sample.time", "version": "1.0" }] }, {{TestSettings.Manifest("sample.clock", TestSettings.Zone, clockRisk)}}"""),
            Entry("sample.time", """ "provides": [{ "contract": "sample.time", "version": "1.0", "hash": "" }], "sets": ["time.ready"]"""),
        ]);
        Assert.IsEmpty(result.Errors);
        return new DeploymentPlan(result.Plan!, result.Policy!, null);

        static ServiceEntry Entry(string id, string content = "") => new() { Path = $"services/{id}", Manifest = ServiceManifest.Parse(Encoding.UTF8.GetBytes(Manifest(id, "1.0.0", content))) };
    }
}
