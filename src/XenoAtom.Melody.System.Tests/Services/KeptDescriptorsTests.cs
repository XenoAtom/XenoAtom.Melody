// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class KeptDescriptorsTests
{
    private readonly KeptDescriptors _kept = new();
    private readonly List<int> _closed = [];
    private int _lastNumber;

    [TestMethod]
    public void Descriptors_AreKeptByServiceAndName()
    {
        _kept.Keep("a", [], "socket", Create());
        _kept.Keep("a", [], "data", Create());
        _kept.Keep("b", [], "socket", Create());
        CollectionAssert.AreEqual(new[] { ("data", 2), ("socket", 1) }, Get("a"));
        CollectionAssert.AreEqual(new[] { ("socket", 3) }, Get("b"));
        Assert.IsEmpty(Get("c"));

        // The same name again replaces it.
        _kept.Keep("a", [], "socket", Create());
        CollectionAssert.AreEqual(new[] { ("data", 2), ("socket", 4) }, Get("a"));
        CollectionAssert.AreEqual(new[] { 1 }, _closed);

        _kept.Dispose();
        CollectionAssert.AreEquivalent(new[] { 1, 2, 3, 4 }, _closed);
        Assert.IsEmpty(Get("a"));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("Socket")]
    [DataRow("a b")]
    [DataRow("../a")]
    [DataRow("kernel-log")]
    public void WrongName_IsRefusedAndTheDescriptorClosed(string? name)
    {
        JsonRpcException exception = Assert.ThrowsExactly<JsonRpcException>(() => _kept.Keep("a", ["kernel-log"], name!, Create()));
        Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, exception.Code);
        CollectionAssert.AreEqual(new[] { 1 }, _closed);
        Assert.IsEmpty(Get("a"));
    }

    [TestMethod]
    public void OnlySoMany_AreKeptForAService()
    {
        // All of them travel to the next process in one message, with those that System opens.
        for (int i = 1; i < KeptDescriptors.MaxOfService; i++) _kept.Keep("a", ["kernel-log"], $"file{i}", Create());
        JsonRpcException exception = Assert.ThrowsExactly<JsonRpcException>(() => _kept.Keep("a", ["kernel-log"], "other", Create()));
        Assert.AreEqual(JsonRpcErrorCodes.Exhausted, exception.Code);
        CollectionAssert.AreEqual(new[] { KeptDescriptors.MaxOfService }, _closed);

        // One can still be replaced, and another service has its own places.
        _kept.Keep("a", ["kernel-log"], "file1", Create());
        _kept.Keep("b", ["kernel-log"], "other", Create());
        Assert.HasCount(KeptDescriptors.MaxOfService - 1, Get("a"));
        CollectionAssert.AreEqual(new[] { KeptDescriptors.MaxOfService, 1 }, _closed);
    }

    [TestMethod]
    public void OnlyAServiceThatComesBack_KeepsThem()
    {
        ServiceState[] states = Enum.GetValues<ServiceState>();
        ServiceStatus[] services = [.. states.Select(static state => new ServiceStatus(state.ToString(), "1.0.0", state, default, null, 0))];
        foreach (ServiceState state in states) _kept.Keep(state.ToString(), [], "data", Create());
        _kept.Keep("gone", [], "data", Create());
        _kept.CloseUnused(services, static _ => true);
        Assert.IsEmpty(_closed, "Another version comes.");
        _kept.CloseUnused(services, static _ => false);
        CollectionAssert.AreEquivalent(new[] { ServiceState.Stopped, ServiceState.Failed }, states.Where(state => Get(state.ToString()).Length == 0).ToArray());
        Assert.IsEmpty(Get("gone"));
        Assert.HasCount(3, _closed);
    }

    /// <summary>A service that the PC has sent, or that was started again with diagnostics, can open what the installed one cannot.</summary>
    [TestMethod]
    public void NormalStart_GetsNothingThatOnlyDevelopmentOpens()
    {
        using var kept = new KeptDescriptors(static descriptor => descriptor.DangerousGetRawFd() is 1 or 4);
        kept.Keep("a", [], "card", Create(), isDevelopment: true);
        kept.Keep("a", [], "listener", Create(), isDevelopment: true);
        kept.Keep("a", [], "before", Create());
        kept.Keep("b", [], "listener", Create(), isDevelopment: true);
        CollectionAssert.AreEqual(new[] { ("before", 3), ("card", 1), ("listener", 2) }, GetForStart(isDevelopment: true));
        Assert.IsEmpty(_closed);
        CollectionAssert.AreEqual(new[] { ("before", 3), ("card", 1) }, GetForStart(isDevelopment: false));
        CollectionAssert.AreEqual(new[] { 2 }, _closed);
        CollectionAssert.AreEqual(new[] { ("before", 3), ("card", 1) }, GetForStart(isDevelopment: true), "It does not come back.");

        // Whoever has kept it last counts.
        kept.Keep("a", [], "before", Create(), isDevelopment: true);
        kept.Keep("a", [], "listener", Create());
        CollectionAssert.AreEqual(new[] { ("card", 1), ("listener", 6) }, GetForStart(isDevelopment: false));
        CollectionAssert.AreEqual(new[] { 2, 3, 5 }, _closed);
        Assert.IsEmpty(kept.GetForStart("c", isDevelopment: false));

        (string, int)[] GetForStart(bool isDevelopment) => [.. kept.GetForStart("a", isDevelopment).Select(static item => (item.Name, item.Descriptor.DangerousGetRawFd()))];
    }

    [TestMethod]
    public void OnlyADeviceOrMemory_IsNotOfDevelopment()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Only on Linux.");
        using OwnedFd memory = MemFd.Create("test"u8).ThrowIfError(), socket = UnixSocket.Socket().ThrowIfError(), listener = LoopbackSocket.Listen().ThrowIfError();
        Assert.IsTrue(KeptDescriptors.IsDeviceOrMemory(memory));
        Assert.IsFalse(KeptDescriptors.IsDeviceOrMemory(socket));
        Assert.IsFalse(KeptDescriptors.IsDeviceOrMemory(listener));

        // /dev/shm is a file system in memory, as the folder for diagnostics.
        string file = Path.Combine(Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath(), $"melody-{Guid.NewGuid():N}");
        File.WriteAllText(file, "x");
        try
        {
            foreach ((string path, bool expected) in new[] { ("/dev/null", true), (file, false), (Path.GetDirectoryName(file)!, false), ("/proc/self/ns/net", false), ("/proc/self/status", false) })
            {
                using OwnedFd opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError(path);
                Assert.AreEqual(expected, KeptDescriptors.IsDeviceOrMemory(opened), path);
            }
        }
        finally { File.Delete(file); }
    }

    [TestMethod]
    public async Task OtherVersion_GetsThem_AndSoDoesTheOneFromBefore()
    {
        using var folders = new DeploymentFolders();
        await using DeploymentMachine machine = await DeploymentMachine.StartAsync(folders);
        var starts = new List<string>();
        await machine.Harness.RunAsync(manager =>
        {
            _kept.Follow(manager, machine.Gate, machine.Deployments.IsReplacing);
            _kept.Keep(DeploymentMachine.Clock, [], "card", Create());
            _kept.Keep(DeploymentMachine.Network, [], "card", Create());
        });

        // It works.
        machine.Harness.Launcher.Prepare = Record;
        await machine.DeployAsync(DeploymentMachine.Clock);

        // It does not start, it fails soon after, and it fails for good while it waits for the PC.
        machine.Harness.Launcher.Prepare = process => { Record(process); DeploymentMachine.Break(process, "broken"); machine.Harness.Launcher.Prepare = Record; };
        await machine.AssertUndoneAsync(await machine.Developer.StartAsync(machine.CreateRequest(DeploymentMachine.Clock)), "broken");
        int number = await machine.DeployAsync(DeploymentMachine.Clock, "watching");
        await machine.Harness.ProcessAsync(DeploymentMachine.Clock, static process => process.End(signal: 11));
        await machine.AssertUndoneAsync(number, "signal 11");
        number = await machine.DeployAsync(DeploymentMachine.Network, "watching");
        await machine.Harness.AdvanceAsync(4);
        await machine.UntilAsync(number, "waiting for the PC");
        machine.Harness.Launcher.Prepare = process => { Record(process); DeploymentMachine.BreakDeployed(process, "no cable"); };
        await machine.Harness.ProcessAsync(DeploymentMachine.Network, static process => process.End(signal: 6));
        await machine.Harness.AdvanceAsync(5);
        await machine.AssertUndoneAsync(number, "no cable");
        Assert.IsGreaterThan(8, starts.Count);
        foreach (string start in starts) Assert.EndsWith(" 1", start, string.Join(", ", starts));
        Assert.IsEmpty(_closed);

        // A person stops one, and the other one is not in the image.
        await machine.Harness.RunAsync(static manager => manager.StopAsync(DeploymentMachine.Clock));
        CollectionAssert.AreEqual(new[] { 1 }, _closed);
        machine.Harness.Launcher.Prepare = null;
        await machine.DeployAsync(DeploymentMachine.Hello);
        await machine.Harness.RunAsync(_ => _kept.Keep(DeploymentMachine.Hello, [], "card", Create()));
        await machine.GetResultAsync(await machine.Developer.RemoveAsync(DeploymentMachine.Hello));
        CollectionAssert.AreEqual(new[] { 1, 3 }, _closed);

        void Record(FakeProcess process)
        {
            if (process.Id is DeploymentMachine.Clock or DeploymentMachine.Network) starts.Add($"{process.Id} {_kept.Get(process.Id).Length}");
        }
    }

    private (string, int)[] Get(string service) => [.. _kept.Get(service).Select(static item => (item.Name, item.Descriptor.DangerousGetRawFd()))];

    private OwnedFd Create() => OwnedFd.CreateForTesting(++_lastNumber, number =>
    {
        _closed.Add(number);
        return 0;
    });
}
