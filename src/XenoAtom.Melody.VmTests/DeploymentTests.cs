// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;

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

        // The figure of the plan. Most changes are in the service only.
        await DeployAsync(vm, later, Later, limit: TimeSpan.FromSeconds(2));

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

    private static string CreateProbe(string version)
    {
        string folder = BuiltService.Copy(ProbeProject, $"probe-{version.Split(' ')[1]}");
        BuiltService.ReplaceText(Path.Combine(folder, $"{ProbeProject}.dll"), First, version);
        return folder;
    }

    /// <summary>Deploys a version of the probe, and writes how long it took until it answered.</summary>
    private async Task<ProbeVersion> DeployAsync(MelodyVm vm, string folder, string text, TimeSpan? limit = null)
    {
        var clock = Stopwatch.StartNew();
        var steps = new List<string>();
        Task<DeploymentState> deployment = vm.Device.DeployAsync(folder, state => { lock (steps) steps.Add($"{state.Step} {state.Result} {clock.ElapsedMilliseconds} ms"); });
        ProbeVersion version = await WaitForVersionAsync(vm.Device.Open<IProbe>(), text);
        TestContext.WriteLine($"'{text}' answered {clock.ElapsedMilliseconds} ms after the call of deploy.");
        if (limit is { } time) Assert.IsLessThan(time * VmRun.Current.TimeoutFactor, clock.Elapsed);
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
