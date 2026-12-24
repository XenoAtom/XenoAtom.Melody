// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>Discovery is optional: it cannot prevent a paired PC from reaching the service.</summary>
[TestClass]
[DoNotParallelize]
public sealed class DevlinkAnnouncementTests
{
    [TestMethod]
    public async Task AMaximumLengthMachineName_DoesNotPreventStartup()
    {
        string name = new('a', 64);
        await using PairedMachine machine = await PairedMachine.StartAsync(name, new NoNetworkCards());
        Assert.AreEqual(name, (await machine.Device.Open<IDevlink>().GetDeviceAsync()).Name);
    }

    /// <summary>The PC keeps its connection, its key and its own name for the machine. <c>LocalNetworkTests</c> sees the packets of a change.</summary>
    [TestMethod]
    public async Task AnotherName_CountsAtOnce()
    {
        var system = new NamingSystem();
        system.Names.Writer.TryWrite("lab-1");
        await using PairedMachine machine = await PairedMachine.StartAsync("paired", new NoNetworkCards(), system);
        IDevlink devlink = machine.Device.Open<IDevlink>();
        await WaitForNameAsync("lab-1");

        // The old announcement ends while the new one begins, and the first name can come back.
        foreach (string name in (string[])["3d-printer", "lab-1", "lab-1", "paired"]) system.Names.Writer.TryWrite(name);
        await WaitForNameAsync("paired");

        // There is no announcement to withdraw without a card. Do not spend five seconds waiting for each name.
        foreach (int i in Enumerable.Range(1, 8)) system.Names.Writer.TryWrite(FormattableString.Invariant($"office-{i}"));
        await WaitForNameAsync("office-8");

        // A new System has begun, and the service asks it again.
        Channel<string> next = system.Restart();
        next.Writer.TryWrite("lab-2");
        await WaitForNameAsync("lab-2");
        Assert.AreEqual("paired", machine.Device.Name);

        async Task WaitForNameAsync(string name)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while ((await devlink.GetDeviceAsync(timeout.Token)).Name != name) await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class NamingSystem : IMachine
    {
        internal Channel<string> Names { get; private set; } = Channel.CreateUnbounded<string>();

        internal Channel<string> Restart()
        {
            Channel<string> old = Names;
            Names = Channel.CreateUnbounded<string>();
            old.Writer.Complete(new JsonRpcException(JsonRpcErrorCodes.WrongState, "System ends."));
            return Names;
        }

        public async IAsyncEnumerable<MachineState> WatchStateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await foreach (string name in Names.Reader.ReadAllAsync(cancellationToken)) yield return new MachineState(name, "UTC");
        }
    }

    /// <summary>No cards are supplied to the responder, so it never opens a network socket.</summary>
    private sealed class NoNetworkCards : INetwork
    {
        public Task<NetworkState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(new NetworkState(false, [], [], []));

        public async IAsyncEnumerable<NetworkState> WatchStateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            yield return await GetStateAsync(cancellationToken);
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
    }
}
