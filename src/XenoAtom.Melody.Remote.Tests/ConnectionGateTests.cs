// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using Microsoft.AspNetCore.Connections;
using XenoAtom.Melody.DevlinkService;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>Who keeps a place when somebody without the key opens as many connections as possible.</summary>
[TestClass]
public sealed class ConnectionGateTests
{
    private readonly ConnectionGate _gate = new();

    [TestMethod]
    public void AStrangerWithAnyNumberOfAddresses_NeverEndsAConnectionOfAnAddressWithTheKey()
    {
        Client before = Connect("10.0.0.2");
        before.ShowKey();
        before.Close();
        Assert.AreEqual((0, 0), _gate.Counts);

        Client pc = Connect("10.0.0.2");
        for (int i = 0; i < 5000; i++) Connect($"10.0.{1 + i / 250}.{1 + i % 250}");
        Assert.IsFalse(pc.IsEvicted);
        Assert.AreEqual(ConnectionGate.MaxUnproven, _gate.Counts.Unproven);
        pc.ShowKey();
        Assert.IsTrue(pc.IsIn);
    }

    [TestMethod]
    public void AStrangerWithAFewAddresses_EndsOnlyItsOwnConnections()
    {
        // The machine has not seen this PC before.
        Client pc = Connect("10.0.0.2");
        for (int i = 0; i < 1000; i++) Connect($"10.0.1.{1 + i % 10}");
        Assert.IsFalse(pc.IsEvicted);
        pc.ShowKey();
        Assert.IsTrue(pc.IsIn);
    }

    [TestMethod]
    public void OneAddress_HasOnlyAPartOfThePlaces()
    {
        Client[] clients = [.. Enumerable.Range(0, 100).Select(_ => Connect("10.0.1.1"))];
        Assert.AreEqual(ConnectionGate.MaxUnprovenOfAddress, _gate.Counts.Unproven);
        Assert.HasCount(100 - ConnectionGate.MaxUnprovenOfAddress, clients.Where(static client => client.IsEvicted));
        Assert.IsFalse(clients[^1].IsEvicted, "A new connection always gets a place.");

        // One that has lost its place does not get in anymore.
        Client evicted = clients.First(static client => client.IsEvicted);
        evicted.ShowKey();
        Assert.IsFalse(evicted.IsIn);
    }

    [TestMethod]
    public void OnlyTheLastAddressesWithTheKey_AreRemembered()
    {
        for (int i = 0; i < 100; i++)
        {
            Client client = Connect($"10.0.2.{1 + i}");
            client.ShowKey();
            client.Close();
        }
        Client old = Connect("10.0.2.1"), last = Connect("10.0.2.100");
        for (int i = 0; i < 5000; i++) Connect($"10.0.{3 + i / 250}.{1 + i % 250}");
        Assert.IsTrue(old.IsEvicted);
        Assert.IsFalse(last.IsEvicted);
    }

    private Client Connect(string address) => new(_gate, address);

    private sealed class Client : DefaultConnectionContext
    {
        private readonly ConnectionGate _gate;
        private readonly TaskCompletionSource _end = new();

        internal Client(ConnectionGate gate, string address)
        {
            _gate = gate;
            RemoteEndPoint = new IPEndPoint(IPAddress.Parse(address), 50000);
            _ = gate.Enter(_ => _end.Task)(this);
        }

        internal bool IsEvicted { get; private set; }

        internal bool IsIn { get; private set; }

        public override void Abort(ConnectionAbortedException abortReason) => IsEvicted = true;

        internal void ShowKey() => _ = _gate.Pass(_ =>
        {
            IsIn = true;
            return _end.Task;
        })(this);

        internal void Close() => _end.SetResult();
    }
}
