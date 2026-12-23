// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

public sealed partial class MelodyDevice
{
    /// <summary>Gives the cards of the machine and its devices at USB, with their drivers, and why one does not work.</summary>
    /// <param name="cancellationToken">Cancels it.</param>
    /// <returns>The devices.</returns>
    /// <exception cref="MelodyDeviceException">The machine cannot be reached.</exception>
    /// <exception cref="XenoAtom.JsonRpc.JsonRpcException">The service of the devices has refused the call, or does not run.</exception>
    public async Task<HardwareDevice[]> ListHardwareAsync(CancellationToken cancellationToken = default) =>
        HardwareDevice.From(await Open<IDevices>().ListAsync(cancellationToken).ToArrayAsync(cancellationToken).ConfigureAwait(false));
}
