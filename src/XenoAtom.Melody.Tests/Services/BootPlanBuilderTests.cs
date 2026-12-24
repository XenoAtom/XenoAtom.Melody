// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tests.Services;

[TestClass]
public sealed class BootPlanBuilderTests
{
    /// <summary>Twelve services, about as the image will have them once all plans for services are done.</summary>
    [TestMethod]
    [DataRow(BootPlan.FileName)]
    [DataRow(ServicePolicy.FileName)]
    public void TwelveServices_GiveTheCommittedFiles(string name)
    {
        (ImageDeclaration image, ServiceEntry[] services) = GetTwelveServices();
        BootPlanResult result = BootPlanBuilder.Build(image, services.Reverse());
        Assert.IsEmpty(result.Errors);
        BootPlan plan = result.Plan! with { ImageTime = new(2026, 12, 23, 4, 13, 19, TimeSpan.Zero) };
        string json = name == BootPlan.FileName ? plan.ToJson() : result.Policy!.ToJson();

        string file = $"twelve.{name}";
        if (Environment.GetEnvironmentVariable("MELODY_UPDATE_EXPECTED") == "1") File.WriteAllText(Path.Combine(GetFolder(), file), json);
        else Assert.AreEqual(ReadExpected(file), json, $"When the change is right, write {file} again with MELODY_UPDATE_EXPECTED=1.");

        // System reads what the builder has written.
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        Assert.AreEqual(json, name == BootPlan.FileName ? BootPlan.Parse(utf8).ToJson() : ServicePolicy.Parse(utf8).ToJson());
    }

    [TestMethod]
    public void ImageWithoutServices_IsWrittenAndRead()
    {
        BootPlanResult result = BootPlanBuilder.Build(new ImageDeclaration { Targets = [new("rescue", []) { IsDefault = true }], Grants = [] }, []);

        Assert.IsEmpty(result.Errors);
        Assert.IsEmpty(BootPlan.Parse(Encoding.UTF8.GetBytes(result.Plan!.ToJson())).Services);
        Assert.AreEqual(DateTimeOffset.UnixEpoch, BootPlan.Parse("""{ "format": 1, "defaultTarget": "rescue", "targets": { "rescue": { "services": [] } }, "services": [] }"""u8).ImageTime);
        Assert.IsEmpty(ServicePolicy.Parse(Encoding.UTF8.GetBytes(result.Policy!.ToJson())).Rules);
    }

    [TestMethod]
    public void ContractThatNobodyOffers_IsRefused()
    {
        ServiceEntry client = Service("a.client", uses: [Uses("a.missing")]);
        AssertErrors([Grant("a.client", 900, contracts: ["a.missing"])], [client], "PLAN001: a.client uses a.missing 1.0, and no service offers it.");
    }

    [TestMethod]
    public void OptionalContractThatNobodyOffers_IsLeftOut()
    {
        BootPlanResult result = Build([Grant("a.client", 900)], [Service("a.client", uses: [Uses("a.missing") with { IsOptional = true }])]);
        Assert.IsEmpty(result.Errors);
        Assert.IsEmpty(GetRights(result, "a.client").Contracts);
    }

    [TestMethod]
    public void ContractWithTwoProviders_IsRefused()
    {
        AssertErrors([Grant("a.one", 900), Grant("a.two", 901)], [Service("a.one", provides: [Provides("a.clock")]), Service("a.two", provides: [Provides("a.clock", "1.4")])],
            "PLAN002: a.one and a.two offer the same contract a.clock 1.");
        AssertErrors([Grant("a.one", 900)], [Service("a.one", provides: [Provides("melody.services")])], "PLAN002: melody.system and a.one offer the same contract melody.services 1.");
        AssertErrors([Grant("a.one", 900), Grant("a.two", 901)], [Service("a.one") with { Manifest = Manifest("a.one") with { Sets = ["clock.ready"] } }, Service("a.two") with { Manifest = Manifest("a.two") with { Sets = ["clock.ready"] } }],
            "PLAN002: a.one and a.two set the same condition clock.ready.");
    }

    [TestMethod]
    public void TwoMajorVersions_AreTwoContracts()
    {
        BootPlanResult result = Build([Grant("a.one", 900), Grant("a.two", 901), Grant("a.client", 902, contracts: ["a.clock"])],
            [Service("a.one", provides: [Provides("a.clock")]), Service("a.two", provides: [Provides("a.clock", "2.0")]), Service("a.client", uses: [Uses("a.clock", "2.0")])]);
        Assert.IsEmpty(result.Errors);
        Assert.AreEqual("a.two", result.Plan!.FindProvider("a.clock", 2, out _));
        Assert.IsNull(result.Plan!.FindProvider("a.clock", 3, out _));
    }

    /// <summary>A provider that still serves its old clients. Each client needs at least its minor version within its own major version.</summary>
    [TestMethod]
    [DataRow("1.1", null)]
    [DataRow("2.4", null)]
    [DataRow("1.2", "PLAN005: a.client needs a.clock 1.2, and a.clock offers 1.1.")]
    [DataRow("2.5", "PLAN005: a.client needs a.clock 2.5, and a.clock offers 2.4.")]
    [DataRow("3.0", "PLAN005: a.client needs a.clock 3.0, and a.clock offers 1.1 and a.clock offers 2.4.")]
    public void ProviderOfTwoMajorVersions_ServesTheClientsOfBoth(string version, string? message)
    {
        ServiceRule[] grants = [Grant("a.client", 900, contracts: ["a.clock"]), Grant("a.clock", 901)];
        ServiceEntry[] services = [Service("a.client", uses: [Uses("a.clock", version)]), Service("a.clock", provides: [Provides("a.clock", "1.1"), Provides("a.clock", "2.4")])];
        if (message is not null)
        {
            AssertErrors(grants, services, message);
            return;
        }
        BootPlanResult result = Build(grants, services);
        Assert.IsEmpty(result.Errors);
        Assert.AreEqual(Version(version).Major, GetRights(result, "a.client").Contracts.Single().Major);
    }

    [TestMethod]
    public void Grant_IsForAllMajorVersionsOfAContract()
    {
        ServiceEntry clock = Service("a.clock", provides:
        [
            Provides("a.clock", "1.0", ("set", PermissionLevel.Normal), ("read", PermissionLevel.Sensitive)),
            Provides("a.clock", "2.0", ("set", PermissionLevel.Restricted), ("read", PermissionLevel.Sensitive)),
        ]);
        ServiceEntry client = Service("a.client", uses: [Uses("a.clock", "1.0", ["set"]), Uses("a.clock", "2.0", ["read", "set"])]);
        BootPlanResult result = Build([Grant("a.client", 900, contracts: ["a.clock/set", "a.clock/read"]), Grant("a.clock", 901)], [client, clock]);
        Assert.IsEmpty(result.Errors);
        Assert.AreEqual("a.clock 1: set, a.clock 2: read set", Describe(GetRights(result, "a.client")), "The client gets in each version only what it asks for there.");

        // The level is the one of the version that the client uses: what is harmless in the first one is not in the second one.
        AssertErrors([Grant("a.client", 900, contracts: ["a.clock/read"]), Grant("a.clock", 901)], [client, clock],
            "PLAN004: a.client asks for the permission set of a.clock and the image does not grant it. If it should, its grant needs Contracts = [\"a.clock/set\"].");

        static string Describe(ServiceRights rights) => string.Join(", ", rights.Contracts.Select(static right => $"{right.Contract} {right.Major}: {string.Join(' ', right.Permissions)}"));
    }

    [TestMethod]
    public void WhatIsNotGrantedOfTwoMajorVersions_IsOneMistake()
    {
        ProvidedContract[] provides = [.. new[] { "1.0", "2.0" }.Select(static version => Provides("a.clock", version, ("set", PermissionLevel.Restricted), ("debug", PermissionLevel.Development)))];
        AssertClient([], [], "PLAN004: a.client asks for the contract a.clock and the image does not grant it. If it should, its grant needs Contracts = [\"a.clock\"].");
        AssertClient(["set"], ["a.clock"], "PLAN004: a.client asks for the permission set of a.clock and the image does not grant it. If it should, its grant needs Contracts = [\"a.clock/set\"].");
        AssertClient(["debug"], ["a.clock/debug"], "PLAN009: a.client asks for the permission debug of a.clock, which is for developers. Only an image with [assembly: DevelopmentImage] can grant it.");

        void AssertClient(string[] permissions, string[] grants, string message) => AssertErrors([Grant("a.client", 900, grants), Grant("a.clock", 901)],
            [Service("a.client", uses: [Uses("a.clock", "1.0", permissions), Uses("a.clock", "2.0", permissions)]), Service("a.clock", provides: provides)], message);
    }

    [TestMethod]
    public void ServicesThatWaitForEachOther_AreRefused()
    {
        ServiceEntry a = new() { Path = "a", Manifest = Manifest("a.a") with { WaitFor = ["b.ready"], Sets = ["a.ready"] } };
        ServiceEntry b = new() { Path = "b", Manifest = Manifest("a.b") with { WaitFor = ["a.ready"], Sets = ["b.ready"] } };
        ServiceEntry c = new() { Path = "c", Manifest = Manifest("a.c") with { WaitFor = ["a.ready", "b.ready"] } };
        AssertErrors([Grant("a.a", 900), Grant("a.b", 901), Grant("a.c", 902)], [a, b, c], "PLAN003: No service of this circle can start: a.a waits for b.ready of a.b, a.b waits for a.ready of a.a.");

        ServiceEntry alone = new() { Path = "a", Manifest = Manifest("a.a") with { WaitFor = ["a.ready"], Sets = ["a.ready"] } };
        AssertErrors([Grant("a.a", 900)], [alone], "PLAN003: No service of this circle can start: a.a waits for a.ready of a.a.");
    }

    [TestMethod]
    public void Mistake_NamesTheServicesItBelongsTo()
    {
        // System leaves out the installed packages that a mistake belongs to, and keeps the others.
        Assert.AreEqual("a.client", Errors([Grant("a.client", 900, contracts: ["a.missing"])], [Service("a.client", uses: [Uses("a.missing")])]));
        Assert.AreEqual("a.one a.two", Errors([Grant("a.one", 900), Grant("a.two", 901)], [Service("a.one", provides: [Provides("a.clock")]), Service("a.two", provides: [Provides("a.clock")])]));
        Assert.AreEqual("a.one", Errors([Grant("a.one", 900)], [Service("a.one", provides: [Provides("melody.services")])]), "System is no service of a package.");
        ServiceEntry a = new() { Path = "a", Manifest = Manifest("a.a") with { WaitFor = ["b.ready"], Sets = ["a.ready"] } };
        ServiceEntry b = new() { Path = "b", Manifest = Manifest("a.b") with { WaitFor = ["a.ready"], Sets = ["b.ready"] } };
        Assert.AreEqual("a.a a.b", Errors([Grant("a.a", 900), Grant("a.b", 901)], [a, b]));
        Assert.AreEqual("a.client", Errors([Grant("a.client", 900), Grant("a.clock", 901)], [Service("a.client", uses: [Uses("a.clock")]), Service("a.clock", provides: [Provides("a.clock")])]));
        Assert.AreEqual("a.client", Errors([], [Service("a.client")]));

        static string Errors(ServiceRule[] grants, ServiceEntry[] services) => string.Join(" | ", Build(grants, services).Errors.Select(static error => string.Join(' ', error.Services)));
    }

    [TestMethod]
    [DataRow("contract", "the contract a.clock and the image does not grant it. If it should, its grant needs Contracts = [\"a.clock\"].")]
    [DataRow("permission", "the permission set of a.clock and the image does not grant it. If it should, its grant needs Contracts = [\"a.clock/set\"].")]
    [DataRow("device", "the devices of the class input and the image does not grant it. If it should, its grant needs Devices = [\"input\"].")]
    [DataRow("write", "the devices of the class input, also to write, and the image does not grant it. If it should, its grant needs Devices = [\"input:write\"].")]
    [DataRow("kernel", "the kernel right SetTime and the image does not grant it. If it should, its grant needs KernelRights = [KernelRight.SetTime].")]
    [DataRow("program", "the program mkfs.fat and the image does not grant it. If it should, its grant needs Programs = [\"mkfs.fat\"].")]
    [DataRow("network", "the network and the image does not grant it. If it should, its grant needs Network = true.")]
    [DataRow("port", "the port 7701 and the image does not grant it. If it should, its grant needs ListenPorts = [7701].")]
    public void WhatIsNotGranted_IsRefused(string what, string message)
    {
        (ServiceRequests request, ServiceRule grant) = what switch
        {
            "contract" => (new ServiceRequests { Contracts = [Uses("a.clock")] }, Grant("a.client", 900)),
            "permission" => (new ServiceRequests { Contracts = [Uses("a.clock", permissions: ["set"])] }, Grant("a.client", 900, contracts: ["a.clock", "a.other/set"])),
            "device" => (new ServiceRequests { Devices = [new DeviceRequest { Class = "input" }] }, Grant("a.client", 900) with { Devices = ["gpu"] }),
            "write" => (new ServiceRequests { Devices = [new DeviceRequest { Class = "input", ReadWrite = true }] }, Grant("a.client", 900) with { Devices = ["input"] }),
            "kernel" => (new ServiceRequests { Kernel = [KernelRight.SetTime] }, Grant("a.client", 900) with { KernelRights = [KernelRight.ReadKernelLog] }),
            "program" => (new ServiceRequests { Programs = ["mke2fs", "mkfs.fat"] }, Grant("a.client", 900) with { Programs = ["mke2fs"] }),
            "network" => (new ServiceRequests { Network = new() }, Grant("a.client", 900)),
            _ => (new ServiceRequests { Network = new() { Listen = [7700, 7701] } }, Grant("a.client", 900) with { ListenPorts = [7700] }),
        };
        ServiceEntry client = new() { Path = "client", Manifest = Manifest("a.client") with { Use = request } };
        ServiceEntry clock = Service("a.clock", provides: [Provides("a.clock", permissions: ("set", PermissionLevel.Restricted))]);
        AssertErrors([grant, Grant("a.clock", 901)], [client, clock], $"PLAN004: a.client asks for {message}");
    }

    [TestMethod]
    public void AllContracts_AreOnlyForADevelopmentImage()
    {
        ServiceEntry link = new() { Path = "link", Manifest = Manifest("a.link") with { Use = new() { AllContracts = true } } };
        ServiceEntry clock = Service("a.clock", provides: [Provides("a.clock", "2.1", ("ask", PermissionLevel.Normal), ("set", PermissionLevel.Restricted), ("debug", PermissionLevel.Development))]);
        ServiceRule[] grants = [Grant("a.link", 900, ["*"]), Grant("a.clock", 901)];
        AssertErrors(grants, [link, clock], "PLAN009: The grant for a.link has Contracts = [\"*\"], which is every contract with every permission. Only an image with [assembly: DevelopmentImage] can have it.");
        AssertErrors([Grant("a.link", 900), Grant("a.clock", 901)], [link, clock],
            "PLAN004: a.link asks for all contracts and the image does not grant it. If it should, its grant needs Contracts = [\"*\"].");

        BootPlanResult result = BuildForDevelopment(grants, [link, clock]);
        Assert.IsEmpty(result.Errors);
        CollectionAssert.AreEqual(new[] { "melody.services 1: change-settings control power read-settings", "melody.packages 1: apply", "melody.deploy 1: deploy", "melody.selfhost 1: change", "a.clock 2: ask debug set" }, Describe(GetRights(result, "a.link")));

        // The files say it to System, which computes the rights again. Without the word in the plan, the same policy gives nothing.
        BootPlan plan = BootPlan.Parse(Encoding.UTF8.GetBytes(result.Plan!.ToJson()));
        ServiceRule rule = ServicePolicy.Parse(Encoding.UTF8.GetBytes(result.Policy!.ToJson())).Find("a.link")!;
        ServiceRights rights = ServiceRights.Compute(plan, plan.Find("a.link")!.Manifest, rule), none = ServiceRights.Compute(plan with { IsDevelopment = false }, plan.Find("a.link")!.Manifest, rule);
        Assert.HasCount(5, rights.Contracts);
        Assert.IsTrue(rights.AllContracts);
        Assert.IsEmpty(none.Contracts);
        Assert.IsFalse(none.AllContracts);

        static string[] Describe(ServiceRights rights) => [.. rights.Contracts.Select(static right => $"{right.Contract} {right.Major}: {string.Join(' ', right.Permissions.Order(StringComparer.Ordinal))}")];
    }

    [TestMethod]
    public void AllContracts_AreGivenOnlyToWhoAsksForThem()
    {
        ServiceEntry client = Service("a.client", uses: [Uses("a.clock", permissions: ["set"])]);
        ServiceEntry clock = Service("a.clock", provides: [Provides("a.clock", permissions: [("set", PermissionLevel.Restricted), ("read", PermissionLevel.Sensitive)])]);
        BootPlanResult result = BuildForDevelopment([Grant("a.client", 900, ["*"]), Grant("a.clock", 901)], [client, clock]);
        Assert.IsEmpty(result.Errors);
        Assert.IsFalse(GetRights(result, "a.client").AllContracts);
        ContractRight right = GetRights(result, "a.client").Contracts.Single();
        Assert.AreEqual("a.clock", right.Contract);
        CollectionAssert.AreEqual(new[] { "set" }, right.Permissions);
    }

    [TestMethod]
    public void PermissionForDevelopers_IsOnlyForADevelopmentImage()
    {
        ServiceEntry client = Service("a.client", uses: [Uses("a.clock", permissions: ["debug"])]);
        ServiceEntry clock = Service("a.clock", provides: [Provides("a.clock", permissions: ("debug", PermissionLevel.Development))]);
        ServiceRule[] grants = [Grant("a.client", 900, ["a.clock/debug"]), Grant("a.clock", 901)];
        AssertErrors(grants, [client, clock], "PLAN009: a.client asks for the permission debug of a.clock, which is for developers. Only an image with [assembly: DevelopmentImage] can grant it.");
        BootPlanResult result = BuildForDevelopment(grants, [client, clock]);
        Assert.IsEmpty(result.Errors);
        CollectionAssert.AreEqual(new[] { "debug" }, GetRights(result, "a.client").Contracts.Single().Permissions);
        Assert.IsEmpty(ServiceRights.Compute(result.Plan! with { IsDevelopment = false }, client.Manifest, result.Policy!.Find("a.client")!).Contracts.Single().Permissions);
    }

    [TestMethod]
    public void ContractForDevelopers_IsNotInAReleaseImage()
    {
        ServiceEntry client = Service("a.client", uses: [Uses("melody.deploy", permissions: ["deploy"])]);
        ServiceRule[] grants = [Grant("a.client", 900, ["melody.deploy/deploy"])];
        AssertErrors(grants, [client], "PLAN001: a.client uses melody.deploy 1.0, and no service offers it.");
        Assert.IsEmpty(BuildForDevelopment(grants, [client]).Errors);
        AssertErrors([Grant("a.one", 900)], [Service("a.one", provides: [Provides("melody.deploy")])], "PLAN002: melody.system and a.one offer the same contract melody.deploy 1.");
    }

    [TestMethod]
    public void Card_CannotOnlyBeRead()
    {
        ServiceRule grant = Grant("a.client", 900) with { Devices = ["display:write", "gpu:write", "input"] };
        AssertErrors([grant], [Client(isDisplayWritten: false)], "PLAN007: a.client asks for the devices of the class display only to read, but their drivers also draw then. It needs [UseDevice(\"display\", ReadWrite = true)].");
        Assert.IsEmpty(Build([grant], [Client(isDisplayWritten: true)]).Errors);

        static ServiceEntry Client(bool isDisplayWritten) => new()
        {
            Path = "client",
            Manifest = Manifest("a.client") with { Use = new() { Devices = [new() { Class = "gpu", ReadWrite = true }, new() { Class = "display", ReadWrite = isDisplayWritten }, new() { Class = "input" }] } },
        };
    }

    [TestMethod]
    [DataRow("1.3", "PLAN005: a.client needs a.clock 1.3, and a.clock offers 1.1.")]
    [DataRow("2.0", "PLAN005: a.client needs a.clock 2.0, and a.clock offers 1.1.")]
    public void ProviderThatIsTooOld_IsRefused(string version, string message) =>
        AssertErrors([Grant("a.client", 900, contracts: ["a.clock"]), Grant("a.clock", 901)], [Service("a.client", uses: [Uses("a.clock", version)]), Service("a.clock", provides: [Provides("a.clock", "1.1")])], message);

    [TestMethod]
    public void OptionalContractOfAProviderThatIsTooOld_IsRefused()
    {
        // System compares only the major version, so the connection would open.
        AssertErrors([Grant("a.client", 900, contracts: ["a.clock"]), Grant("a.clock", 901)],
            [Service("a.client", uses: [Uses("a.clock", "1.3") with { IsOptional = true }]), Service("a.clock", provides: [Provides("a.clock", "1.1")])], "PLAN005: a.client needs a.clock 1.3, and a.clock offers 1.1.");
    }

    [TestMethod]
    public void ConditionThatNobodySets_IsRefused() =>
        AssertErrors([Grant("a.a", 900)], [new ServiceEntry { Path = "a", Manifest = Manifest("a.a") with { WaitFor = ["network.online"] } }], "PLAN006: a.a waits for network.online, and no service sets it.");

    [TestMethod]
    public void WrongGrant_IsRefused()
    {
        ServiceEntry a = Service("a.a"), b = Service("a.b");
        AssertErrors([Grant("a.a", 900), Grant("a.x", 901)], [a], "PLAN007: There is a grant for 'a.x', which is not in the image.");
        AssertErrors([Grant("a.a", 900), Grant("a.b", 900)], [a, b], "PLAN007: The grants for a.a and a.b have the same Uid 900.");
        AssertErrors([Grant("a.a", 900), Grant("a.a", 901)], [a], "PLAN007: There are 2 grants for a.a.");
        AssertErrors([Grant("a.a", 900)], [a, b], "PLAN007: a.b is in the image without a grant. It needs at least [assembly: Grant(\"a.b\", Uid = …)].");
        AssertErrors([Grant("a.a", 0)], [a], "PLAN007: The grant for a.a is not valid: a.a has the user id 0. It has to be from 900 to 999.");
        AssertErrors([Grant("a.a", 900) with { Contracts = ["a.b/set/read"] }], [a], "PLAN007: The grant for a.a is not valid: a.a has the contract 'a.b/set/read'. It has to be a text such as 'melody.time' or 'melody.time/set'.");
        AssertErrors([Grant("a.a", 900) with { Contracts = [null!] }], [a], "PLAN007: The grant for a.a is not valid: a.a has the contract ''. It has to be a text such as 'melody.time' or 'melody.time/set'.");
        AssertErrors([Grant("a.a", 900) with { Devices = ["input:read"] }], [a], "PLAN007: The grant for a.a is not valid: a.a has the device 'input:read'. It has to be a text such as 'input' or 'input:write'.");
        AssertErrors([Grant("a.a", 900) with { Devices = ["mouse"] }], [a], "PLAN007: The grant for a.a has the class of devices 'mouse', which does not exist. There are disks, display, gpu, input.");
        AssertErrors([Grant("a.a", 900) with { Programs = ["/sbin/mke2fs"] }], [a], "PLAN007: The grant for a.a is not valid: a.a has the program '/sbin/mke2fs', which is not the name of one. It has only letters, digits and the characters '.', '-', '_' and '+', and starts with a letter or a digit.");
        AssertErrors([Grant("a.a", 900) with { ListenPorts = [0] }], [a], "PLAN007: The grant for a.a is not valid: a.a has the port 0. A port is a number from 1 to 65535.");
        AssertErrors([Grant("a.a", 900) with { Limits = new() { MemoryMiB = 0 } }], [a], "PLAN007: The grant for a.a is not valid: The limit for memory is 0. It has to be greater than 0.");
    }

    [TestMethod]
    public void WrongTarget_IsRefused()
    {
        ServiceEntry a = Service("a.a"), b = Service("a.b");
        ServiceRule[] grants = [Grant("a.a", 900), Grant("a.b", 901)];
        AssertErrors(grants, [a, b], "PLAN007: The target main has the service 'a.x', which is not in the image.", new ImageTarget("main", ["a.x"]) { IsDefault = true });
        AssertErrors(grants, [a, b], "PLAN007: The target main includes the target 'other', which does not exist.", new ImageTarget("main", []) { IsDefault = true, Includes = ["other"] });
        AssertErrors(grants, [a, b], "PLAN007: The target main requires a.b, which is not one of its services.", new ImageTarget("main", ["a.a"]) { IsDefault = true, Required = ["a.b"] });
        AssertErrors(grants, [a, b], "PLAN007: The target main includes itself.", new ImageTarget("main", ["a.a"]) { IsDefault = true, Includes = ["main"] });
        AssertErrors(grants, [a, b], "PLAN007: No target has IsDefault = true, so the machine would not know what to start.", new ImageTarget("main", ["a.a"]));
        AssertErrors(grants, [a, b], "PLAN007: 'a.main' is not the name of a target. It has only letters from a to z, digits and hyphens, and starts with a letter.", new ImageTarget("a.main", ["a.a"]) { IsDefault = true });
    }

    [TestMethod]
    public void Settings_OfTheImage_AreInThePlanAndTheLastOneCounts()
    {
        ServiceEntry time = WithSettings("a.time", "servers", "zone");
        var image = new ImageDeclaration { Targets = [new("main", ["a.time"]) { IsDefault = true }], Grants = [Grant("a.time", 900)], Settings = [new("a.time", "servers", "one"), new("a.time", "zone", "")] };
        BootPlanResult result = BootPlanBuilder.Build(image.Add(new ImageDeclaration { Settings = [new("a.time", "servers", "two")] }), [time]);
        Assert.IsEmpty(result.Errors);

        // System reads what the builder has written.
        SortedDictionary<string, string> settings = BootPlan.Parse(Encoding.UTF8.GetBytes(result.Plan!.ToJson())).Find("a.time")!.Settings;
        Assert.AreEqual("servers=two zone=", string.Join(" ", settings.Select(static setting => $"{setting.Key}={setting.Value}")));
    }

    [TestMethod]
    public void WrongSetting_IsRefused()
    {
        ServiceEntry time = WithSettings("a.time", "servers", "zone");
        ServiceRule[] grants = [Grant("a.time", 900), Grant("a.a", 901)];
        AssertSettingError(new("a.x", "servers", "one"), "PLAN008: The image sets 'servers' of 'a.x', which is not in the image.");
        AssertSettingError(new("a.time", "server", "one"), "PLAN008: a.time has no setting 'server'. It has: servers, zone.");
        AssertSettingError(new("a.a", "servers", "one"), "PLAN008: a.a has no setting 'servers'. It has none at all.");
        AssertSettingError(new("a.time", "servers", "one\ntwo"), "PLAN008: The value for the setting 'servers' of a.time has a line break or another control character.");
        AssertSettingError(new("a.time", "servers", new string('a', 1025)), "PLAN008: The value for the setting 'servers' of a.time has more than 1024 characters.");
        AssertSettingError(new("a.time", "servers", null!), "PLAN008: The value for the setting 'servers' of a.time is null.");

        void AssertSettingError(ImageSetting setting, string message)
        {
            BootPlanResult result = BootPlanBuilder.Build(new ImageDeclaration { Targets = [new("main", ["a.time", "a.a"]) { IsDefault = true }], Grants = grants, Settings = [setting] }, [time, Service("a.a")]);
            Assert.AreEqual(message, Assert.ContainsSingle(result.Errors).ToString());
        }
    }

    [TestMethod]
    [DataRow("melody.system")]
    [DataRow("melody.init")]
    public void IdOfTheSystem_IsRefused(string id) => AssertErrors([Grant(id, 900)], [Service(id)], $"PLAN007: No service can have the id {id}. It belongs to the system.");

    [TestMethod]
    public void TwoServicesWithTheSameId_AreRefused() => AssertErrors([Grant("a.a", 900)], [Service("a.a"), Service("a.a")], "PLAN007: The image has 2 services with the id a.a.");

    [TestMethod]
    public void AllMistakes_AreReported()
    {
        BootPlanResult result = Build([Grant("a.x", 900)], [Service("a.a", uses: [Uses("a.missing")])]);
        CollectionAssert.AreEquivalent(new[] { "PLAN001", "PLAN007", "PLAN007" }, result.Errors.Select(static error => error.Code).ToArray());
        Assert.IsNull(result.Plan);
        Assert.IsNull(result.Policy);
    }

    [TestMethod]
    public void ImageThatExtendsAnother_AddsToItsTargetsAndChangesTheDefault()
    {
        var image = new ImageDeclaration { Targets = [new("base", ["a.a"]) { Required = ["a.a"] }, new("desktop", []) { Includes = ["base"], IsDefault = true }], Grants = [Grant("a.a", 900)] };
        var extension = new ImageDeclaration { Targets = [new("base", ["a.b"]) { IsDefault = true }], Grants = [Grant("a.b", 901)] };
        Assert.IsFalse(image.Add(extension).IsDevelopment);
        Assert.IsTrue(image.Add(extension with { IsDevelopment = true }).Add(extension).IsDevelopment, "An image that extends a development image is one too.");
        BootPlanResult result = BootPlanBuilder.Build(image.Add(extension), [Service("a.a"), Service("a.b")]);
        Assert.IsEmpty(result.Errors);
        Assert.AreEqual("base", result.Plan!.DefaultTarget);
        CollectionAssert.AreEqual(new[] { "a.a", "a.b" }, result.Plan.Targets["desktop"].Services);
        CollectionAssert.AreEqual(new[] { "a.a" }, result.Plan.Targets["desktop"].Required);
    }

    [TestMethod]
    public void Rights_AreWhatIsAskedForAndGranted()
    {
        ServiceEntry clock = Service("a.clock", provides: [Provides("a.clock", permissions: [("ask", PermissionLevel.Normal), ("read", PermissionLevel.Sensitive), ("set", PermissionLevel.Restricted)])]);
        var asks = new ServiceRequests
        {
            Contracts = [Uses("a.clock", permissions: ["ask", "read"])],
            Devices = [new() { Class = "input" }],
            Kernel = [KernelRight.SetTime],
            Programs = ["mke2fs"],
            Network = new() { Listen = [7700] },
        };
        ServiceRule granted = Grant("a.client", 900, contracts: ["a.clock/read", "a.clock/set", "melody.services/power"]) with
        {
            Devices = ["input:write", "gpu"],
            KernelRights = [KernelRight.ReadKernelLog, KernelRight.SetTime],
            Programs = ["mkfs.fat", "mke2fs"],
            ListenPorts = [7700, 7701],
            Limits = new() { MemoryMiB = 100, Processes = 10 },
        };
        ServiceEntry client = new() { Path = "client", Manifest = Manifest("a.client") with { Use = asks, Limits = new() { MemoryMiB = 50, Processes = 20 } } };
        BootPlanResult result = Build([granted, Grant("a.clock", 901)], [client, clock]);
        Assert.IsEmpty(result.Errors);

        ServiceRights rights = GetRights(result, "a.client");
        Assert.AreEqual(900u, rights.UserId);
        ContractRight contract = rights.Contracts.Single();
        Assert.AreEqual("a.clock", contract.Contract);
        CollectionAssert.AreEqual(new[] { "ask", "read" }, contract.Permissions, "A harmless permission needs no grant, and one that is not asked for is not given.");
        Assert.AreEqual(new DeviceRequest { Class = "input" }, rights.Devices.Single());
        CollectionAssert.AreEqual(new[] { KernelRight.SetTime }, rights.Kernel);
        CollectionAssert.AreEqual(new[] { "mke2fs" }, rights.Programs);
        CollectionAssert.AreEqual(new[] { 7700 }, rights.Network!.Listen);
        Assert.IsFalse(rights.State);
        Assert.AreEqual(new ResourceLimits { MemoryMiB = 50, Processes = 10, CpuPercent = 100, OpenFiles = 512 }, rights.Limits);

        // System computes them again. A changed service cannot get more than the policy has.
        ServiceRights changed = ServiceRights.Compute(result.Plan!, client.Manifest with { Use = asks with { Programs = ["e2fsck"], Devices = [new() { Class = "gpu", ReadWrite = true }, new() { Class = "display" }], Network = new() { Listen = [80] } } }, result.Policy!.Find("a.client")!);
        Assert.AreEqual(new DeviceRequest { Class = "gpu" }, changed.Devices.Single());
        Assert.IsEmpty(changed.Programs);
        Assert.IsEmpty(changed.Network!.Listen);
        Assert.ThrowsExactly<ArgumentException>(() => ServiceRights.Compute(result.Plan!, client.Manifest, result.Policy!.Find("a.clock")!));
    }

    [TestMethod]
    [DataRow("\"format\": 1", "\"format\": 2", "boot-plan.json has the format 2.")]
    [DataRow("\"defaultTarget\": \"main\"", "\"defaultTarget\": \"other\"", "The target 'other' does not exist.")]
    [DataRow("\"path\": \"services/a.a\"", "\"path\": \"../a.a\"", "'../a.a' is not the path of a folder.")]
    [DataRow("\"path\": \"services/a.a\"", "\"path\": \"\"", "'' is not the path of a folder.")]
    [DataRow("\"id\": \"a.a\"", "\"id\": \"a\"", "'a' is not a valid name.")]
    [DataRow("\"id\": \"a.a\"", "\"id\": \"a.b\"", "The target main has the service 'a.a', which does not exist.")]
    [DataRow("        \"a.a\"", "        null", "The target main is null, or has a value that is null.")]
    [DataRow("      \"services\": [", "      \"required\": [null], \"services\": [", "The target main is null, or has a value that is null.")]
    [DataRow("\"start\": \"demand\"", "\"start\": 1", "boot-plan.json cannot be read")]
    [DataRow("\"start\": \"demand\"", "\"start\": \"demand\", \"later\": true", "boot-plan.json cannot be read")]
    [DataRow("\"path\": \"services/a.a\"", "\"path\": \"services/a.a\", \"settings\": { \"color\": \"red\" }", "a.a has no setting 'color'. It has none at all.")]
    public void WrongPlan_IsRefusedWithTheReason(string text, string replacement, string message)
    {
        string json = Build([Grant("a.a", 900)], [Service("a.a") with { Path = "services/a.a" }]).Plan!.ToJson();
        Assert.Contains(text, json);
        StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => BootPlan.Parse(Encoding.UTF8.GetBytes(json.Replace(text, replacement)))).Message, message);
    }

    [TestMethod]
    [DataRow("\"format\": 2", "\"format\": 1", "policy.json has the format 1.")]
    [DataRow("\"uid\": 900", "\"uid\": 0", "a.a has the user id 0.")]
    [DataRow("\"uid\": 901", "\"uid\": 900", "Two rules have the user id 900.")]
    [DataRow("\"id\": \"a.b\"", "\"id\": \"a.a\"", "The service a.a has two rules.")]
    [DataRow("\"signer\": \"image\"", "\"signer\": \"me\"", "a.a has the unknown signer 'me'.")]
    public void WrongPolicy_IsRefusedWithTheReason(string text, string replacement, string message)
    {
        string json = Build([Grant("a.a", 900), Grant("a.b", 901)], [Service("a.a"), Service("a.b")]).Policy!.ToJson();
        Assert.Contains(text, json);
        StringAssert.Contains(Assert.ThrowsExactly<InvalidDataException>(() => ServicePolicy.Parse(Encoding.UTF8.GetBytes(json.Replace(text, replacement)))).Message, message);
    }

    [TestMethod]
    [DataRow("image", 1_000_001, "a.a has the user id 1000001. It has to be from 900 to 999.")]
    [DataRow("pc", 899, "a.a has the user id 899. It has to be from 1000001 to 1099999, or the one of the service of the image that it replaces.")]
    [DataRow("nuget.org/XenoAtom", 1_100_000, "a.a has the user id 1100000. It has to be from 1000001 to 1099999, or the one of the service of the image that it replaces.")]
    [DataRow("nuget.org/", 1_000_001, "a.a has the unknown signer 'nuget.org/'.")]
    [DataRow("pc", 1_000_001, null)]
    [DataRow("nuget.org/XenoAtom", 1_099_999, null)]
    [DataRow("nuget.org/XenoAtom", 905, null)]
    public void RuleOfAPackage_HasAUserOfPackages_OrTheOneOfTheServiceThatItReplaces(string signer, int uid, string? problem) =>
        Assert.AreEqual(problem, (Grant("a.a", uid) with { Signer = signer }).FindProblem());

    private static ServiceRights GetRights(BootPlanResult result, string id) => ServiceRights.Compute(result.Plan!, result.Plan!.Find(id)!.Manifest, result.Policy!.Find(id)!);

    private static void AssertErrors(ServiceRule[] grants, ServiceEntry[] services, string message, params ImageTarget[] targets)
    {
        BootPlanResult result = Build(grants, services, targets);
        Assert.IsNull(result.Plan);
        Assert.AreEqual(message, string.Join("\n", result.Errors.Select(static error => error.ToString())));
    }

    private static BootPlanResult Build(ServiceRule[] grants, ServiceEntry[] services, params ImageTarget[] targets) => BootPlanBuilder.Build(Declare(grants, services, targets), services);

    private static BootPlanResult BuildForDevelopment(ServiceRule[] grants, ServiceEntry[] services) => BootPlanBuilder.Build(Declare(grants, services, []) with { IsDevelopment = true }, services);

    private static ImageDeclaration Declare(ServiceRule[] grants, ServiceEntry[] services, ImageTarget[] targets) => new()
    {
        Grants = grants,
        Targets = targets.Length > 0 ? targets : [new("main", [.. services.Select(static service => service.Id).Distinct()]) { IsDefault = true }],
    };

    private static ServiceRule Grant(string id, int uid, string[]? contracts = null) => new() { Id = id, Uid = uid, Contracts = contracts ?? [] };

    private static ServiceManifest Manifest(string id) => new() { Id = id, Version = "1.0.0", Entry = $"{id}.dll", Start = ServiceStart.Demand };

    private static ServiceEntry Service(string id, ProvidedContract[]? provides = null, ContractRequest[]? uses = null) =>
        new() { Path = $"services/{id}", Manifest = Manifest(id) with { Provides = provides ?? [], Use = new() { Contracts = uses ?? [] } } };

    private static ServiceEntry WithSettings(string id, params string[] settings) =>
        new() { Path = $"services/{id}", Manifest = Manifest(id) with { OldSettings = [.. settings.Select(static name => new SettingDefinition { Name = name, Description = "…" })] } };

    private static ContractVersion Version(string text) => ContractVersion.TryParse(text, out ContractVersion version) ? version : throw new ArgumentException(text);

    private static ProvidedContract Provides(string contract, string version = "1.0", params (string Name, PermissionLevel Level)[] permissions) =>
        new() { Contract = contract, Version = Version(version), Hash = "sha256:00", Permissions = new(permissions.ToDictionary(static item => item.Name, static item => item.Level), StringComparer.Ordinal) };

    private static ContractRequest Uses(string contract, string version = "1.0", string[]? permissions = null) => new() { Contract = contract, Version = Version(version), Permissions = permissions ?? [] };

    /// <summary>Reads a file from the assembly, because the tests also run on Melody, where the source does not exist.</summary>
    private static string ReadExpected(string file)
    {
        using var reader = new StreamReader(typeof(BootPlanBuilderTests).Assembly.GetManifestResourceStream(file)!);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    private static string GetFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

    private static (ImageDeclaration, ServiceEntry[]) GetTwelveServices()
    {
        ServiceEntry[] services =
        [
            Boot("melody.log", new() { Kernel = [KernelRight.ReadKernelLog], State = true }, [Provides("melody.log", "1.2", ("add-source", PermissionLevel.Restricted), ("read", PermissionLevel.Sensitive))]),
            Boot("melody.crash", new() { Contracts = [Uses("melody.services")], State = true }, [Provides("melody.crash", permissions: ("read", PermissionLevel.Sensitive))]),
            Boot("melody.devices", new(), [Provides("melody.devices")], sets: ["devices.ready"]),
            Demand("melody.storage", new(), [Provides("melody.storage", permissions: ("prepare", PermissionLevel.Restricted))]),
            Boot("melody.network", new() { Contracts = [Uses("melody.devices")], Network = new() { Listen = [68, 546] } }, [Provides("melody.network")], waitFor: ["devices.ready"], sets: ["network.online"]),
            Boot("melody.time", new() { Contracts = [Uses("melody.network")], Kernel = [KernelRight.SetTime], Network = new() }, [Provides("melody.time", permissions: ("set", PermissionLevel.Restricted))], sets: ["clock.synchronized"]),
            Boot("melody.input", new() { Contracts = [Uses("melody.devices"), Uses("melody.services", permissions: ["power"])], Devices = [new() { Class = "input" }] }, [Provides("melody.input", permissions: ("read", PermissionLevel.Sensitive))], waitFor: ["devices.ready"]),
            Boot("melody.display", new() { Contracts = [Uses("melody.input", permissions: ["read"])], Devices = [new() { Class = "display", ReadWrite = true }] }, [Provides("melody.display")], waitFor: ["devices.ready"]),
            Boot("melody.dashboard", new() { Contracts = [Uses("melody.display"), Uses("melody.log", "1.1", ["read"]), Uses("melody.services", permissions: ["control"])] }, []),
            Demand("melody.demo", new() { Contracts = [Uses("melody.display")], Devices = [new() { Class = "gpu", ReadWrite = true }] }, []),
            Demand("melody.update", new() { Contracts = [Uses("melody.network"), Uses("melody.packages", permissions: ["apply"])], State = true }, [Provides("melody.update", permissions: ("install", PermissionLevel.Restricted))], waitFor: ["clock.synchronized", "network.online"]),
            Boot("sample.clock", new() { Contracts = [Uses("melody.time", permissions: ["set"])] }, [Provides("sample.clock", "2.3")]) with { Path = "/melody/packages/sample.clock" },
        ];
        services[^2] = services[^2] with { Manifest = services[^2].Manifest with { Limits = new() { MemoryMiB = 200 } } };
        var image = new ImageDeclaration
        {
            Targets =
            [
                new("rescue", ["melody.log", "melody.crash", "melody.devices", "melody.storage", "melody.input"]),
                new("headless", ["melody.network", "melody.time", "melody.update"]) { Includes = ["rescue"], Required = ["melody.log"] },
                new("desktop", ["melody.display", "melody.dashboard"]) { Includes = ["headless"], Required = ["melody.display"], IsDefault = true },
                new("headless", ["sample.clock"]),
            ],
            Grants =
            [
                Grant("sample.clock", 912, ["melody.time/set"]),
                Grant("melody.log", 901) with { KernelRights = [KernelRight.ReadKernelLog] },
                Grant("melody.crash", 902, ["melody.services"]),
                Grant("melody.devices", 903),
                Grant("melody.storage", 904) with { Limits = new() { MemoryMiB = 64, OpenFiles = 64 } },
                Grant("melody.network", 905, ["melody.devices"]) with { ListenPorts = [68, 546] },
                Grant("melody.time", 906, ["melody.network"]) with { KernelRights = [KernelRight.SetTime], Network = true },
                Grant("melody.update", 908, ["melody.network", "melody.packages/apply"]) with { Limits = new() { MemoryMiB = 256 } },
                Grant("melody.display", 909, ["melody.input/read"]) with { Devices = ["display:write"], CreateScopes = ["app"], Limits = new() { MemoryMiB = 512, Processes = 64, CpuPercent = 200 } },
                Grant("melody.input", 910, ["melody.devices", "melody.services/power"]) with { Devices = ["input"] },
                Grant("melody.dashboard", 911, ["melody.display", "melody.log/read", "melody.services/control"]),
                Grant("melody.demo", 913, ["melody.display"]) with { Devices = ["gpu:write"] },
            ],
        };
        return (image, services);

        static ServiceEntry Boot(string id, ServiceRequests use, ProvidedContract[] provides, string[]? waitFor = null, string[]? sets = null) => Create(id, ServiceStart.Boot, use, provides, waitFor, sets);

        static ServiceEntry Demand(string id, ServiceRequests use, ProvidedContract[] provides, string[]? waitFor = null) => Create(id, ServiceStart.Demand, use, provides, waitFor, null);

        static ServiceEntry Create(string id, ServiceStart start, ServiceRequests use, ProvidedContract[] provides, string[]? waitFor, string[]? sets) =>
            new() { Path = $"services/{id}", Manifest = Manifest(id) with { Start = start, Use = use, Provides = provides, WaitFor = waitFor ?? [], Sets = sets ?? [] } };
    }
}
