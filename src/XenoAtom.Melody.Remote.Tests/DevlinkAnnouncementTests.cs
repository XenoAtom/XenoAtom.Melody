// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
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
