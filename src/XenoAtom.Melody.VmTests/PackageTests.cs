// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Packages are installed, updated, taken back and removed on a running machine. Whatever happens, the machine runs the old set or the new one, and a package gets only what a person has accepted.
/// </summary>
[TestClass]
public sealed partial class PackageTests : VmTest
{
    private const string ProbeProject = "XenoAtom.Melody.ProbeService", Probe = "test.probe", State = "/melody/state/test.probe/kept";
    private const string First = "The first version.", Newer = "The newer version.", Later = "The later version.", Wrong = "The wrong version.";

    [TestMethod]
    public async Task A_package_is_installed_updated_and_removed()
    {
        string newer = CreateProbe(Newer), later = CreateProbe(Later);
        using VmDisk disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk });
        await vm.Console.WaitForAsync("Confirmed active generation");
        IProbe probe = vm.Device.Open<IProbe>();
        Assert.AreEqual(First, (await probe.GetVersionAsync()).Text);
        ModuleFramework framework = await TestPackages.GetFrameworkAsync(vm.Device);

        // It takes the place of the probe of the image, with its user, and asks for a directory for its data.
        await InstallAsync(vm, TestPackages.Create(newer, "1.1.0", framework, WithState));
        await WaitForVersionAsync(probe, Newer);
        Assert.AreEqual(992, GetUser(await probe.GetProcessAsync()), "It has the user of the service of the image, which owns its data.");
        Assert.IsFalse(await vm.Device.HasDiagnosticsAsync(Probe, TestContext.CancellationToken), "A package starts without diagnostics, as a service of the image.");
        Assert.AreEqual("allowed", await probe.TryAsync("create", State));
        Dictionary<string, int> others = await GetOtherProcessesAsync(vm);

        await InstallAsync(vm, TestPackages.Create(later, "1.2.0", framework, WithState));
        await WaitForVersionAsync(probe, Later);
        Assert.AreEqual("allowed", await probe.TryAsync("read", State), "The new version finds the data.");

        Assert.AreEqual(DeploymentResult.Done, (await vm.Device.UndoPackagesAsync()).Result);
        await WaitForVersionAsync(probe, Newer);
        Assert.AreEqual("allowed", await probe.TryAsync("read", State));
        AssertSameProcesses(others, await GetOtherProcessesAsync(vm));
        Assert.AreEqual("1.1.0", (await vm.Device.ListPackagesAsync()).Single().Version);

        // The machine starts again completely, and the tool comes again, as a person runs it after a restart: a connection from before looks alive until its first call.
        await vm.ResetAsync();
        await vm.Console.WaitForAsync("Confirmed active generation");
        await using var again = new MelodyDevice(vm.Device.Device, VmTestFolder.Current.Key, new MelodyDeviceOptions { Deadline = TimeSpan.FromSeconds(60) * VmRun.Current.TimeoutFactor });
        probe = again.Open<IProbe>();
        await WaitForVersionAsync(probe, Newer);

        Assert.AreEqual(DeploymentResult.Done, (await again.RemovePackageAsync(Probe)).Result);
        await WaitForVersionAsync(probe, First);
        Assert.IsEmpty(await again.ListPackagesAsync());
    }

    [TestMethod]
    public async Task A_package_that_fails_is_undone()
    {
        string newer = CreateProbe(Newer), wrong = CreateProbe(Wrong);
        using VmDisk disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk });
        IProbe probe = vm.Device.Open<IProbe>();
        ModuleFramework framework = await TestPackages.GetFrameworkAsync(vm.Device);
        await InstallAsync(vm, TestPackages.Create(newer, "1.1.0", framework));
        await WaitForVersionAsync(probe, Newer);

        PackageCandidate candidate = await CheckAsync(vm, TestPackages.Create(wrong, "1.2.0", framework));
        UpdateState state = await vm.Device.InstallPackageAsync(candidate.Sha256, Accept(candidate));
        TestContext.WriteLine(state.Error);
        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.Contains("never starts", state.Error ?? string.Empty);
        Assert.AreEqual(Newer, (await probe.GetVersionAsync()).Text);
        Assert.AreEqual("1.1.0", (await vm.Device.ListPackagesAsync()).Single().Version);
    }

    [TestMethod]
    public async Task A_power_cut_during_an_installation()
    {
        string newer = CreateProbe(Newer);
        using VmDisk disk = await VmDisk.CreatePreparedAsync();
        string? package = null;

        // The step after which the power goes, and the version that runs after it.
        foreach ((string step, string version) in new[] { ("extracted", First), ("stored", First), ("applied", First), ("named", Newer) })
        {
            using var cut = new CancellationTokenSource();
            Task<UpdateState> installation;
            await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = [$"melody.test_crash=package-{step}"], IsLongTest = true }))
            {
                Assert.AreEqual(First, (await vm.Device.Open<IProbe>().GetVersionAsync()).Text, "The power went before the set was named.");
                Assert.IsEmpty(await vm.Device.ListPackagesAsync());

                // A machine that never confirms a start begins to repair itself.
                await vm.Console.WaitForAsync("Confirmed active generation");
                package ??= TestPackages.Create(newer, "1.1.0", await TestPackages.GetFrameworkAsync(vm.Device));
                PackageCandidate candidate = await CheckAsync(vm, package);
                installation = vm.Device.InstallPackageAsync(candidate.Sha256, Accept(candidate), cancellationToken: cut.Token);
                // A service writes to the log, and not to the console.
                await RetryAsync($"the stop after the step '{step}'", async _ => ((await vm.LogsAsync(warningsOnly: true)).Contains($"stops after the step '{step}'", StringComparison.Ordinal), true));
                if (step == "applied") Assert.AreEqual(Newer, (await vm.Device.Open<IProbe>().GetVersionAsync()).Text, "System runs the new set, which is not named yet.");
                cut.Cancel();
            }
            await Assert.ThrowsAsync<OperationCanceledException>(() => installation);
            TestContext.WriteLine($"The power went after the step '{step}': {version} runs next.");
            if (version == Newer)
            {
                await using var vm = await MelodyVm.StartAsync(new() { Disk = disk, IsLongTest = true });
                await WaitForVersionAsync(vm.Device.Open<IProbe>(), Newer);
                Assert.AreEqual("1.1.0", (await vm.Device.ListPackagesAsync()).Single().Version);
            }
        }
    }

    [TestMethod]
    public async Task Rights_must_be_accepted()
    {
        string newer = CreateProbe(Newer);
        using VmDisk disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk });
        IProbe probe = vm.Device.Open<IProbe>();
        Assert.StartsWith("refused", await probe.TryAsync("bind-tcp", "7000"));
        string package = TestPackages.Create(newer, "1.1.0", await TestPackages.GetFrameworkAsync(vm.Device), static manifest => manifest with { Use = manifest.Use with { Network = new NetworkRequest { Listen = [7000] } } });

        PackageCandidate candidate = await CheckAsync(vm, package);
        TestContext.WriteLine(string.Join('\n', candidate.Check.Rights.Select(static right => $"{right.Name} {right.Level} {right.NeedsAcceptance}: {right.Description}")));
        Assert.IsTrue(candidate.Check.Rights.Single(static right => right.Name == "listen:7000").NeedsAcceptance);
        Assert.IsTrue(candidate.Check.Rights.Single(static right => right.Name == $"replace:{Probe}").NeedsAcceptance);

        UpdateState refused = await vm.Device.InstallPackageAsync(candidate.Sha256, [.. Accept(candidate).Where(static name => name != "listen:7000")]);
        TestContext.WriteLine(refused.Error);
        Assert.AreEqual(DeploymentResult.Undone, refused.Result);
        Assert.Contains("--accept listen:7000", refused.Error ?? string.Empty);
        Assert.IsEmpty(await vm.Device.ListPackagesAsync());
        Assert.AreEqual(First, (await probe.GetVersionAsync()).Text);

        await InstallAsync(vm, package);
        await WaitForVersionAsync(probe, Newer);
        Assert.AreEqual("allowed", await probe.TryAsync("bind-tcp", "7000"));
    }

    [TestMethod]
    public async Task Packages_survive_a_new_image()
    {
        string newer = CreateProbe(Newer), granted = BuiltService.Copy("XenoAtom.Melody.GrantedProbeService", "granted");
        VmImage update = await VmImage.BuildAsync("update");
        using VmDisk disk = await VmDisk.FromImageAsync(await VmImage.WithTestServices);
        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, IsLongTest = true });

        // The setup mode prepares the disk first, and has no packages.
        await vm.Console.WaitForAsync("Confirmed active generation");
        IProbe probe = vm.Device.Open<IProbe>();
        ModuleFramework framework = await TestPackages.GetFrameworkAsync(vm.Device);
        await InstallAsync(vm, TestPackages.Create(newer, "1.1.0", framework, WithState));

        // As long as the image has a probe too, the settings belong to the image.
        SettingsOutcome setting = await vm.Device.ChangeSettingsAsync(Probe, (await vm.Device.GetSettingsAsync(Probe)).View, [new("label", SettingEditKind.Set, "\"of the image\"")]);
        Assert.AreEqual(SettingsResult.Saved, setting.Change?.Result, setting.Change?.Error);

        // The new image has neither the probes nor the clock that this one uses.
        await InstallAsync(vm, TestPackages.Create(granted, "1.1.0", framework));
        await WaitForVersionAsync(probe, Newer);
        Assert.AreEqual(992, GetUser(await probe.GetProcessAsync()));
        Assert.AreEqual("allowed", await probe.TryAsync("create", State));

        ImageUpdate result = await vm.UpdateAsync(update);
        TestContext.WriteLine($"The image was updated in {result.Total.TotalSeconds:0.0} s.");
        await WaitForVersionAsync(probe, Newer);

        // Without the probe of the image, the package has a user of its own. Its data comes with it, or it would not even start.
        int user = GetUser(await probe.GetProcessAsync());
        Assert.IsGreaterThan(999_999, user);
        Assert.AreEqual("allowed", await probe.TryAsync("read", State));

        // Now they would belong to the source of the package, and it never sees those of another owner.
        SettingsState settings = await vm.Device.GetSettingsAsync(Probe);
        Assert.AreEqual((0, "{}"), (settings.Revision, settings.Overrides));
        Assert.IsNull((await probe.GetVersionAsync()).Label);
        string moved = $"The data of {Probe} belonged to the user 992.";
        await RetryAsync("the line of System about the data", _ => Task.FromResult((vm.Console.Text.Contains(moved, StringComparison.Ordinal), true)));
        TestContext.WriteLine(vm.Console.Text.Split('\n').First(line => line.Contains(moved, StringComparison.Ordinal)));
        InstalledPackage[] packages = await vm.Device.ListPackagesAsync();
        Assert.IsNull(packages.Single(static package => package.Id == Probe).Problem);
        string? problem = packages.Single(static package => package.Id == "test.granted").Problem;
        TestContext.WriteLine(problem);
        Assert.Contains("sample.clock", problem ?? string.Empty);
        // It is not part of the services, and the error tells why.
        JsonRpcException why = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Device.Open<IServices>().ExplainAsync("test.granted"));
        TestContext.WriteLine(why.Message);
        Assert.AreEqual(JsonRpcErrorCodes.NotFound, why.Code);
        Assert.Contains("sample.clock", why.Message);
    }

    [TestMethod]
    public async Task A_release_image_refuses_strangers()
    {
        string newer = CreateProbe(Newer);
        using VmDisk disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.strict=1"] });
        ModuleFramework framework = await TestPackages.GetFrameworkAsync(vm.Device);

        MelodyDeviceException unsigned = await Assert.ThrowsAsync<MelodyDeviceException>(() => CheckAsync(vm, TestPackages.Create(newer, "1.1.0", framework)));
        TestContext.WriteLine(unsigned.Message);
        Assert.Contains("not signed", unsigned.Message);

        MelodyDeviceException stranger = await Assert.ThrowsAsync<MelodyDeviceException>(() => CheckAsync(vm, TestPackages.Create(newer, "1.1.0", framework, owners: ["somebody-else"])));
        TestContext.WriteLine(stranger.Message);
        Assert.Contains("somebody-else", stranger.Message);

        // The owner is trusted, but not with kernel rights, nor with the place of a service of the image.
        PackageCandidate kernel = await CheckAsync(vm, TestPackages.Create(newer, "1.1.0", framework, static manifest => manifest with { Use = manifest.Use with { Kernel = [KernelRight.SetTime] } }, [TestPackages.TrustedOwner]));
        string errors = string.Join(' ', kernel.Check.Errors);
        TestContext.WriteLine($"{kernel.Check.Source}: {errors}");
        Assert.Contains(PlanError.NotTrusted, errors);
        Assert.Contains("kernel:set-time", errors);
        UpdateState refused = await vm.Device.InstallPackageAsync(kernel.Sha256, Accept(kernel));
        Assert.AreEqual(DeploymentResult.Undone, refused.Result);
        Assert.IsEmpty(await vm.Device.ListPackagesAsync());

        // An image is refused before any of its files is sent.
        VmImage image = await VmImage.WithTestServices;
        string json = await File.ReadAllTextAsync(Path.Combine(image.Folder, Storage.SystemDiskLayout.ImageInfoFileName));
        JsonRpcException noSignature = await Assert.ThrowsAsync<JsonRpcException>(() => vm.Device.Open<IUpdate>().InstallImageAsync(new ImageFiles(json, null)));
        TestContext.WriteLine(noSignature.Message);
        Assert.AreEqual(UpdateErrorCodes.Refused, noSignature.Code);
    }

    private static ServiceManifest WithState(ServiceManifest manifest) => manifest with { Use = manifest.Use with { State = true } };

    private static string CreateProbe(string version)
    {
        string folder = BuiltService.Copy(ProbeProject, $"probe-{version.Split(' ')[1]}");
        BuiltService.ReplaceText(Path.Combine(folder, $"{ProbeProject}.dll"), First, version);
        return folder;
    }

    /// <summary>Sends a package and checks it. An internal error of melody.update comes with the warnings of its log, which the console does not show.</summary>
    private static async Task<PackageCandidate> CheckAsync(MelodyVm vm, string path)
    {
        try
        {
            return await vm.Device.CheckPackageAsync(path);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.InternalError)
        {
            // An entry begins with its time, and the lines of its exception follow it.
            var log = new StringBuilder();
            bool isUpdate = false;
            foreach (string line in (await vm.LogsAsync(warningsOnly: true)).Split('\n'))
            {
                if (line.StartsWith('[')) isUpdate = line.Contains("[melody.update]", StringComparison.Ordinal);
                if (isUpdate) log.Append(line).Append('\n');
            }
            throw new AssertFailedException($"melody.update failed to check the package: {exception.Message}\n{log}", exception);
        }
    }

    /// <summary>Accepts all that a package asks for, as a person does after reading it.</summary>
    private static string[] Accept(PackageCandidate candidate) => [.. candidate.Check.Rights.Where(static right => right.NeedsAcceptance).Select(static right => right.Name)];

    /// <summary>Sends a package, accepts its rights and installs it, and writes how long each part took.</summary>
    private async Task InstallAsync(MelodyVm vm, string path)
    {
        var clock = Stopwatch.StartNew();
        PackageCandidate candidate = await CheckAsync(vm, path);
        TimeSpan checkTime = clock.Elapsed;
        Assert.IsEmpty(candidate.Check.Errors, string.Join(' ', candidate.Check.Errors));
        var steps = new List<string>();
        UpdateState state = await vm.Device.InstallPackageAsync(candidate.Sha256, Accept(candidate), progress => { lock (steps) steps.Add($"{progress.Step} {clock.ElapsedMilliseconds} ms"); });
        lock (steps) TestContext.WriteLine($"{candidate.Check.Id} {candidate.Check.Version}: sent and checked in {checkTime.TotalMilliseconds:0} ms, then {string.Join(", ", steps)}, {clock.ElapsedMilliseconds} ms in all.");
        Assert.AreEqual(DeploymentResult.Done, state.Result, state.Error);
    }

    private Task<ProbeVersion> WaitForVersionAsync(IProbe probe, string text) => RetryAsync($"'{text}'", async cancellationToken =>
    {
        ProbeVersion version = await probe.GetVersionAsync(cancellationToken);
        return (version.Text == text, version);
    });

    /// <summary>Gets the process of each running service except the probe.</summary>
    private static async Task<Dictionary<string, int>> GetOtherProcessesAsync(MelodyVm vm) =>
        (await vm.Device.Open<IServices>().ListAsync()).Where(static service => service.Id != Probe && service.ProcessId is not null).ToDictionary(static service => service.Id, static service => service.ProcessId!.Value);

    /// <summary>Checks that each service that ran before still runs in the same process. A service that starts on demand can have ended.</summary>
    private static void AssertSameProcesses(Dictionary<string, int> before, Dictionary<string, int> after)
    {
        string[] boot = ["melody.log", "melody.time", "melody.network", "melody.devlink", "melody.update"];
        foreach (string id in boot) Assert.IsTrue(after.ContainsKey(id), $"{id} does not run.");
        foreach ((string id, int process) in after.Where(service => before.ContainsKey(service.Key)))
            Assert.AreEqual(before[id], process, $"{id} was started again.");
    }

    private static int GetUser(ProbeProcess process) => int.Parse(UserLine().Match(process.Status).Groups[1].Value);

    [GeneratedRegex(@"^Uid:\s+(\d+)", RegexOptions.Multiline)]
    private static partial Regex UserLine();
}
