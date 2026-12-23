// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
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
        foreach (ServiceState state in states) _kept.Keep(state.ToString(), [], "data", Create());
        _kept.CloseUnused([.. states.Select(static state => new ServiceStatus(state.ToString(), "1.0.0", state, default, null, 0))]);
        CollectionAssert.AreEquivalent(new[] { ServiceState.Stopped, ServiceState.Failed }, states.Where(state => Get(state.ToString()).Length == 0).ToArray());
        Assert.HasCount(2, _closed);
    }

    private (string, int)[] Get(string service) => [.. _kept.Get(service).Select(static item => (item.Name, item.Descriptor.DangerousGetRawFd()))];

    private OwnedFd Create() => OwnedFd.CreateForTesting(++_lastNumber, number =>
    {
        _closed.Add(number);
        return 0;
    });
}
