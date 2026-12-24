// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What a changed service does to the plan and the policy of the machine.</summary>
[TestClass]
public sealed class DeploymentPlanTests
{
    private static readonly DeploymentPlan s_installed = CreateInstalled();

    [TestMethod]
    public void ServiceOfTheImage_KeepsItsRule()
    {
        ServiceEntry changed = Read("sample.clock", """ "use": { "contracts": [{ "contract": "sample.log", "version": "1.0", "permissions": ["read"] }] }""");
        DeploymentPlan plan = DeploymentPlan.Create(s_installed, s_installed, changed)!;
        Assert.IsNull(plan.FindProblem());
        Assert.IsNull(plan.MissingGrant);
        Assert.AreSame(changed.Manifest, plan.Plan.Find("sample.clock")!.Manifest);
        Assert.AreEqual(changed.Path, plan.Plan.Find("sample.clock")!.Path);
        Assert.AreSame(s_installed.Plan.Find("sample.log"), plan.Plan.Find("sample.log"), "The manager sees by this that nothing has changed.");
        Assert.AreEqual(s_installed.Policy.ToJson(), plan.Policy.ToJson());
    }

    [TestMethod]
    public void ServiceOfTheImage_KeepsTheSettingsOfTheImage()
    {
        DeploymentPlan plan = DeploymentPlan.Create(s_installed, s_installed, Read("sample.set", TestSettings.Manifest("sample.set", $"{TestSettings.Zone}, {TestSettings.Place}")))!;
        Assert.IsNull(plan.FindProblem());
        Assert.AreEqual("""{"zone":"Europe/Paris"}""", plan.Plan.Find("sample.set")!.Settings["sample.set"].ToString());
    }

    [TestMethod]
    [DataRow("place", "PLAN008: The value of the image for 'zone' of sample.set is not possible. There is no such setting.")]
    [DataRow("short", "PLAN008: The value of the image for 'zone' of sample.set is not possible. This must have at most 5 characters.")]
    [DataRow("none", "PLAN008: The image sets values of sample.set, and sample.set 1.0.0 has no settings with this name.")]
    public void SettingsOfTheImageThatDoNotFit_AreFound(string settings, string expected) => Assert.AreEqual(expected, DeploymentPlan.Create(s_installed, s_installed, Read("sample.set", settings switch
    {
        "place" => TestSettings.Manifest("sample.set", TestSettings.Place),
        "short" => TestSettings.Manifest("sample.set", TestSettings.Zone.Replace("20", "5")),
        _ => "",
    }))!.FindProblem());

    [TestMethod]
    [DataRow("sample.clock", """ "use": { "kernel": ["set-time"] }""", "PLAN004: sample.clock asks for the kernel right SetTime and the image does not grant it. If it should, its grant needs KernelRights = [KernelRight.SetTime].")]
    [DataRow("sample.log", """ "provides": []""", "PLAN001: sample.clock uses sample.log 1.0, and no service offers it.")]
    [DataRow("sample.new", """ "provides": [{ "contract": "sample.log", "version": "1.0", "hash": "" }]""", "PLAN002: sample.log and sample.new offer the same contract sample.log 1.")]
    [DataRow("melody.init", "", "PLAN007: No service can have the id melody.init. It belongs to the system.")]
    [DataRow("sample.new", """ "waitFor": ["sample.never"]""", "PLAN006: sample.new waits for sample.never, and no service sets it.")]
    public void MistakesOfThePlan_AreFound(string id, string content, string expected) => Assert.AreEqual(expected, DeploymentPlan.Create(s_installed, s_installed, Read(id, content))!.FindProblem());

    [TestMethod]
    public void UnknownService_GetsWhatItAsksFor()
    {
        ServiceEntry service = Read("sample.new", """
            "use": {
                "contracts": [
                    { "contract": "sample.log", "version": "1.0", "permissions": ["read", "tail"] },
                    { "contract": "melody.services", "version": "1.0" },
                    { "contract": "sample.maybe", "version": "2.1", "optional": true, "permissions": ["set"] }],
                "devices": [{ "class": "input" }, { "class": "gpu", "readWrite": true }],
                "kernel": ["set-time", "read-kernel-log"],
                "programs": ["mke2fs"],
                "network": { "listen": [80, 443] }
            },
            "limits": { "memoryMiB": 200, "openFiles": 512 }
            """);
        DeploymentPlan plan = DeploymentPlan.Create(s_installed, s_installed, service)!;
        Assert.IsNull(plan.FindProblem());
        Assert.AreEqual("[assembly: Grant(\"sample.new\", Uid = 991, Contracts = [\"sample.log/read\", \"melody.services\", \"sample.maybe/set\"], Devices = [\"input\", \"gpu:write\"], " +
            "KernelRights = [KernelRight.SetTime, KernelRight.ReadKernelLog], Programs = [\"mke2fs\"], ListenPorts = [80, 443], MemoryMiB = 200)]", plan.MissingGrant);
        ServiceRights rights = ServiceRights.Compute(plan.Plan, service.Manifest, plan.Policy.Find("sample.new")!);
        CollectionAssert.AreEqual(new[] { "read", "tail" }, rights.Contracts[0].Permissions, "One comes with the contract, so its grant is not in the line.");
        CollectionAssert.AreEqual(new[] { "mke2fs" }, rights.Programs);
        Assert.AreEqual((200, 32), (rights.Limits.MemoryMiB, rights.Limits.Processes));

        // The next version of it keeps the user, whose files are in its folder. It has the new requests, not those of the version before.
        ServiceEntry next = Read("sample.new", """ "use": { "network": {} }""");
        DeploymentPlan second = DeploymentPlan.Create(s_installed, plan, next)!;
        Assert.IsNull(second.FindProblem());
        Assert.AreEqual("[assembly: Grant(\"sample.new\", Uid = 991, Network = true)]", second.MissingGrant);
        Assert.IsEmpty(second.Policy.Find("sample.new")!.KernelRights);
    }

    [TestMethod]
    public void UnknownService_CanHaveAllContracts()
    {
        DeploymentPlan plan = DeploymentPlan.Create(s_installed, s_installed, Read("sample.new", """ "use": { "allContracts": true }"""))!;
        Assert.IsNull(plan.FindProblem());
        Assert.AreEqual("[assembly: Grant(\"sample.new\", Uid = 991, Contracts = [\"*\"])]", plan.MissingGrant);
    }

    [TestMethod]
    public void UnknownServices_GetDifferentUsers_UntilNoneIsLeft()
    {
        DeploymentPlan plan = s_installed;
        for (int uid = 991; uid <= 999; uid++)
        {
            plan = DeploymentPlan.Create(s_installed, plan, Read($"sample.new{uid}"))!;
            Assert.AreEqual(uid, plan.Policy.Find($"sample.new{uid}")!.Uid);
        }
        Assert.IsNull(plan.FindProblem());
        Assert.IsNull(DeploymentPlan.Create(s_installed, plan, Read("sample.more")));
    }

    [TestMethod]
    public void Restore_BringsTheInstalledVersionBack()
    {
        DeploymentPlan plan = DeploymentPlan.Create(s_installed, s_installed, Read("sample.clock"))!;
        plan = DeploymentPlan.Create(s_installed, plan, Read("sample.new"))!;
        plan = DeploymentPlan.Restore(s_installed, plan, "sample.clock");
        Assert.AreSame(s_installed.Plan.Find("sample.clock"), plan.Plan.Find("sample.clock"));
        Assert.IsNotNull(plan.Plan.Find("sample.new"));
        plan = DeploymentPlan.Restore(s_installed, plan, "sample.new");
        Assert.AreEqual((s_installed.Plan.ToJson(), s_installed.Policy.ToJson()), (plan.Plan.ToJson(), plan.Policy.ToJson()));
    }

    private static DeploymentPlan CreateInstalled()
    {
        var image = new ImageDeclaration
        {
            IsDevelopment = true,
            Targets = [new ImageTarget("base", ["sample.log"]) { Required = ["sample.log"] }, new ImageTarget("full", ["sample.clock"]) { Includes = ["base"], IsDefault = true }],
            Grants =
            [
                new ServiceRule { Id = "sample.log", Uid = 990 },
                new ServiceRule { Id = "sample.clock", Uid = 910, Contracts = ["sample.log/read"] },
                new ServiceRule { Id = "sample.set", Uid = 911 },
            ],
            Settings = [new ImageSetting("sample.set", "zone", "Europe/Paris")],
        };
        BootPlanResult result = BootPlanBuilder.Build(image,
        [
            Read("sample.log", """ "provides": [{ "contract": "sample.log", "version": "1.0", "hash": "", "permissions": { "read": "sensitive", "tail": "normal" } }]"""),
            Read("sample.clock", """ "use": { "contracts": [{ "contract": "sample.log", "version": "1.0" }] }"""),
            Read("sample.set", TestSettings.Manifest("sample.set", TestSettings.Zone)),
        ]);
        Assert.IsEmpty(result.Errors);
        return new DeploymentPlan(result.Plan!, result.Policy!, null);
    }

    private static ServiceEntry Read(string id, string content = "") => new()
    {
        Path = $"/deployed/{id}",
        Manifest = ServiceManifest.Parse(Encoding.UTF8.GetBytes($$"""{ "format": 2, "id": "{{id}}", "version": "1.0.0", "entry": "Test.dll", "start": "demand"{{(content.Length > 0 ? "," : "")}} {{content}} }""")),
    };
}
