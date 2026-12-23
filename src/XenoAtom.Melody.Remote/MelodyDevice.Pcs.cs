// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

public sealed partial class MelodyDevice
{
    /// <summary>Lets another PC in, which then has full control of the machine too.</summary>
    /// <param name="name">The name of the PC: letters from a to z, digits and hyphens.</param>
    /// <param name="key">Its <see cref="PcKey.Hash"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the PC can connect.</returns>
    /// <exception cref="JsonRpcException">The machine refuses the name or the key, has too many PCs, or does not answer.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine.</exception>
    public async Task AddPcAsync(string name, string key, CancellationToken cancellationToken = default)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        await Open<IDevlink>().AddPcAsync(name, key, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Lets a PC that was added no longer in, and closes its connections.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the PC has no connection any more.</returns>
    /// <exception cref="JsonRpcException">There is no such PC, or the machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">It is this PC, or somebody else has claimed the machine.</exception>
    public async Task RemovePcAsync(string name, CancellationToken cancellationToken = default)
    {
        IDevlink devlink = Open<IDevlink>();
        if (Array.Exists(await devlink.ListPcsAsync(cancellationToken).ConfigureAwait(false), pc => pc.Name == name && pc.Key == _key.Hash))
            throw new MelodyDeviceException($"'{name}' is this PC, so it would lose the machine before it knows whether that has worked.", "Do it on another PC that the machine lets in.");
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        await devlink.RemovePcAsync(name, cancellationToken).ConfigureAwait(false);
    }
}
