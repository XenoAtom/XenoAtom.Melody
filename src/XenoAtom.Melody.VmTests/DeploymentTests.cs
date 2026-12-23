// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The PC replaces parts of a running machine. Each deployment works, or the version from before is back.
/// </summary>
[TestClass]
public sealed class DeploymentTests : VmTest
{
    private const string ProbeProject = "XenoAtom.Melody.ProbeService", SharedAssembly = "XenoAtom.Melody.Services.dll";
    private const string First = "The first version.", Newer = "The newer version.", Later = "The later version.", Wrong = "The wrong version.";

    [TestMethod]
    public async Task A_changed_service_runs_without_a_new_image()
    {
        string newer = CreateProbe(Newer), later = CreateProbe(Later), wrong = CreateProbe(Wrong);
        Guid module = BuiltService.ChangeModuleId(Path.Combine(newer, SharedAssembly));
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices });
        IProbe probe = vm.Device.Open<IProbe>();
        ProbeVersion first = await probe.GetVersionAsync();
        Assert.AreEqual(First, first.Text);
        Assert.AreNotEqual(module, first.SharedModule);

        // Its assembly of the shared framework has the same version as the one of the machine.
        ProbeVersion version = await DeployAsync(vm, newer, Newer);
        Assert.AreEqual(module, version.SharedModule, "The service still uses the assembly of the shared framework.");

        // Most changes are in the service only.
        await DeployAsync(vm, later, Later);

        // The version from before is the deployed one, and not the one of the image.
        DeploymentState state = await vm.Device.DeployAsync(wrong);
        TestContext.WriteLine($"{state.Error}");
        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        Assert.IsTrue(state.Error!.Contains("never starts", StringComparison.Ordinal) || state.Messages.Any(static message => $"{message.Text}{message.Exception}".Contains("never starts", StringComparison.Ordinal)), string.Join('\n', state.Messages.Select(static message => message.Text)));
        Assert.AreEqual(Later, (await WaitForVersionAsync(probe, Later)).Text);

        // Nothing of it stays.
        Assert.AreEqual(DeploymentResult.Done, (await vm.Device.UndeployAsync("test.probe")).Result);
        await WaitForVersionAsync(probe, First);
        await DeployAsync(vm, newer, Newer);
        await vm.ResetAsync();
        Assert.AreEqual(first, await WaitForVersionAsync(probe, First));
    }

    [TestMethod]
    public async Task A_deployment_survives_its_connection()
    {
        string network = BuiltService.Copy("XenoAtom.Melody.NetworkService", "network"), devlink = BuiltService.Copy("XenoAtom.Melody.DevlinkService", "devlink");
        await using var vm = await MelodyVm.StartAsync(new() { IsLongTest = true });

        // Both are between the PC and System, so only a new connection proves that they work.
        await DeployDoorAsync(network, "melody.network");
        await DeployDoorAsync(devlink, "melody.devlink");

        // Nobody confirms the next one, because the cable is pulled before it starts.
        Task? cable = null;
        var clock = Stopwatch.StartNew();
        Task<DeploymentState> deployment = vm.Device.DeployAsync(devlink, _ => cable ??= vm.SetCableAsync(false));
        await Task.Delay(TimeSpan.FromSeconds(33), TestContext.CancellationToken);
        Assert.IsFalse(deployment.IsCompleted);
        Assert.IsNotNull(cable);
        await cable;
        await vm.SetCableAsync(true);
        DeploymentState state = await deployment;
        TestContext.WriteLine($"{state.Result} after {clock.Elapsed.TotalSeconds:0.0} s: {state.Error}");
        Assert.AreEqual(DeploymentResult.Undone, state.Result);

        // The machine is ready for the next one, and the PC gets in again and again.
        Assert.AreEqual(DeploymentResult.Done, (await vm.Device.UndeployAsync("melody.network")).Result);
        Assert.AreEqual(DeploymentResult.Done, (await vm.Device.UndeployAsync("melody.devlink")).Result);

        async Task DeployDoorAsync(string folder, string service)
        {
            var time = Stopwatch.StartNew();
            var steps = new List<string>();
            DeploymentState state = await vm.Device.DeployAsync(folder, state => steps.Add($"{state.Step} {state.Result} {time.ElapsedMilliseconds} ms"));
            TestContext.WriteLine($"{service}: {string.Join(", ", steps)}");
            Assert.AreEqual(DeploymentResult.Done, state.Result, state.Error);
        }
    }

    [TestMethod]
    public async Task A_new_System_is_deployed()
    {
        VmImage image = await VmImage.WithTestServices;
        string folder = Path.Combine(VmTestFolder.Current.Path, "generations");
        string[] ids = await VmImage.BuildGenerationsAsync(folder, "", "works", "broken", "unconfirmed");
        Assert.AreEqual(image.GenerationId, ids[0], "The builder gives the same files another id.");
        (string works, string broken) = (ids[1], ids[2]);

        using var disk = VmDisk.CreateBlank();
        await using var vm = await MelodyVm.StartAsync(new() { Image = image, Disk = disk, KernelArguments = [$"melody.test_crash=system-start,{broken}"], IsLongTest = true });
        string[] services = await WaitForGenerationAsync(ids[0], ["melody.devlink", "melody.network", "melody.time"]);

        JsonRpcException same = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Device.DeployAsync(Path.Combine(folder, "same")));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, same.Code, same.Message);

        // It also sends the files, as each one with a change does. The goal is 5 s on a PC that does nothing else.
        var clock = Stopwatch.StartNew();
        Task<DeploymentState> deployment = DeployAsync("works");
        await WaitForGenerationAsync(works, services);
        TestContext.WriteLine($"{services.Length} services were ready {clock.Elapsed.TotalSeconds:0.00} s after the call of deploy: {string.Join(", ", services)}");
        Assert.IsLessThan(TimeSpan.FromSeconds(20) * VmRun.Current.TimeoutFactor, clock.Elapsed);
        DeploymentState state = await deployment;
        Assert.AreEqual(DeploymentResult.Done, state.Result, state.Error);

        // The previous one is the deployed one, and not the one of the image.
        state = await DeployAsync("broken");
        Assert.AreEqual(DeploymentResult.Undone, state.Result);
        await WaitForGenerationAsync(works, services);

        // The PC goes away before it confirms, and then the machine loses its power.
        using (var tool = new CancellationTokenSource())
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => DeployAsync("unconfirmed", state =>
            {
                if (state.NeedsConfirmation) tool.Cancel();
            }, tool.Token));
        }
        await vm.ResetAsync();
        await WaitForGenerationAsync(works, services);

        async Task<DeploymentState> DeployAsync(string label, Action<DeploymentState>? onState = null, CancellationToken cancellationToken = default)
        {
            var time = Stopwatch.StartNew();
            var steps = new List<string>();
            try
            {
                DeploymentState state = await vm.Device.DeployAsync(Path.Combine(folder, label), state =>
                {
                    steps.Add($"{state.Step} {state.Result} {time.ElapsedMilliseconds} ms");
                    onState?.Invoke(state);
                }, cancellationToken);
                if (state.Error is not null) steps.Add(state.Error);
                return state;
            }
            finally
            {
                TestContext.WriteLine($"{label}: {string.Join(", ", steps)}");
            }
        }

        // Returns the services that are ready.
        Task<string[]> WaitForGenerationAsync(string id, string[] services) => RetryAsync($"the generation '{id}' with {string.Join(", ", services)}", async cancellationToken =>
        {
            DeviceInfo info = await vm.Device.Open<IDevlink>().GetDeviceAsync(cancellationToken);
            string[] ready = [.. (await vm.Device.Open<IServices>().ListAsync(cancellationToken)).Where(static service => service.State == ServiceState.Ready).Select(static service => service.Id)];
            return (info.Generation == id && services.All(ready.Contains), ready);
        });
    }

    private static string CreateProbe(string version)
    {
        string folder = BuiltService.Copy(ProbeProject, $"probe-{version.Split(' ')[1]}");
        BuiltService.ReplaceText(Path.Combine(folder, $"{ProbeProject}.dll"), First, version);
        return folder;
    }

    /// <summary>Deploys a version of the probe, and writes how long it took until it answered. The goal is 2 s on a PC that does nothing else.</summary>
    private async Task<ProbeVersion> DeployAsync(MelodyVm vm, string folder, string text)
    {
        var clock = Stopwatch.StartNew();
        var steps = new List<string>();
        Task<DeploymentState> deployment = vm.Device.DeployAsync(folder, state => { lock (steps) steps.Add($"{state.Step} {state.Result} {clock.ElapsedMilliseconds} ms"); });
        ProbeVersion version = await WaitForVersionAsync(vm.Device.Open<IProbe>(), text);
        TestContext.WriteLine($"'{text}' answered {clock.ElapsedMilliseconds} ms after the call of deploy.");
        Assert.IsLessThan(TimeSpan.FromSeconds(10) * VmRun.Current.TimeoutFactor, clock.Elapsed);
        DeploymentState state = await deployment;
        lock (steps) TestContext.WriteLine(string.Join(", ", steps));
        Assert.AreEqual(DeploymentResult.Done, state.Result, state.Error);
        return version;
    }

    private Task<ProbeVersion> WaitForVersionAsync(IProbe probe, string text) => RetryAsync($"'{text}'", async cancellationToken =>
    {
        ProbeVersion version = await probe.GetVersionAsync(cancellationToken);
        return (version.Text == text, version);
    });
}
