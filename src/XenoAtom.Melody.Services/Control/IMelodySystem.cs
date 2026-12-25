// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services.Control;

/// <summary>What System offers to the process of each service, over the same connection as <see cref="IMelodyProcess"/>.</summary>
[MelodyContract("melody.system", 1, Json = typeof(ControlJson), MaxAttachments = 16)]
public interface IMelodySystem
{
    /// <summary>
    /// Connects the service with the one that offers a contract. There is no answer: the first calls wait in the connection until the other service runs.
    /// System refuses by closing the connection with a reason, such as <see cref="JsonRpcErrorCodes.Denied"/>.
    /// </summary>
    /// <param name="contract">The contract to call.</param>
    /// <param name="version">Its major version.</param>
    /// <param name="connection">The end of a <c>SOCK_SEQPACKET</c> pair that the other service gets.</param>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    /// <returns>A task that ends when the message is sent.</returns>
    [OneWay]
    Task OpenAsync(string contract, int version, OwnedFd connection, CancellationToken cancellationToken);

    /// <summary>
    /// Connects a paired PC with the service that offers a contract, as <see cref="OpenAsync"/> does. System only listens to <c>melody.devlink</c> here, and only <c>melody.settings</c> learns which PC it is.
    /// </summary>
    /// <param name="contract">The contract to call.</param>
    /// <param name="version">Its major version.</param>
    /// <param name="pc">The PC.</param>
    /// <param name="connection">The end of a <c>SOCK_SEQPACKET</c> pair that the other service gets.</param>
    /// <param name="cancellationToken">Not used, because there is no answer.</param>
    /// <returns>A task that ends when the message is sent.</returns>
    [OneWay]
    Task OpenForPcAsync(string contract, int version, RelayedPc pc, OwnedFd connection, CancellationToken cancellationToken);

    /// <summary>
    /// Tells that a paired PC has lost its access. System ends its connections, and nobody can allow what it has asked for any more. The call fails with <see cref="JsonRpcErrorCodes.Denied"/> for everybody
    /// except <c>melody.devlink</c>.
    /// </summary>
    /// <param name="key">The key of the PC, as in <see cref="RelayedPc.Key"/>.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends when this has happened.</returns>
    Task RemovePcAsync(string key, CancellationToken cancellationToken);

    /// <summary>Sets a condition of the machine.</summary>
    /// <param name="name">The condition. The service has a <see cref="SetsConditionAttribute"/> for it.</param>
    /// <param name="value">The value.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends when the condition is set.</returns>
    Task SetConditionAsync(string name, bool value, CancellationToken cancellationToken);

    /// <summary>Lets System hold a descriptor. The next process of this service gets it in <see cref="StartInfo.Descriptors"/>.</summary>
    /// <param name="name">The name. A descriptor that System already holds with this name is closed.</param>
    /// <param name="descriptor">The descriptor.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends when System has it.</returns>
    Task KeepAsync(string name, OwnedFd descriptor, CancellationToken cancellationToken);

    /// <summary>
    /// Asks for a change of the settings of this service. When System accepts it, no other change can begin, and the service has 10 seconds to use the new values and to tell it with <see cref="UseSettingsAsync"/>.
    /// Otherwise the old ones come back, with <see cref="IMelodyProcess.UseSettingsAsync"/> in a live group or with a new start. <see cref="IMelodyProcess.KeepSettingsAsync"/> tells that the new values are saved.
    /// </summary>
    /// <param name="request">The change.</param>
    /// <param name="cancellationToken">Not used: a change that System has accepted goes on.</param>
    /// <returns>What is wrong with the change, or the new values.</returns>
    Task<ServiceSettingsAnswer> ChangeSettingsAsync(ServiceSettingsRequest request, CancellationToken cancellationToken);

    /// <summary>Tells what the service has done with the values of <see cref="ChangeSettingsAsync"/>. It fails with <see cref="JsonRpcErrorCodes.WrongState"/> when System does not wait for it any more.</summary>
    /// <param name="problem">Why it cannot use them, or <see langword="null"/> when it does so now.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends when System knows it.</returns>
    Task UseSettingsAsync(string? problem, CancellationToken cancellationToken);
}
