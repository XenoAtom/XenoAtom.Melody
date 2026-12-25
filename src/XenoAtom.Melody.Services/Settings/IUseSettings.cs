// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Uses other values of a live group of settings while the service runs. The class of a service implements it for each parameter of its constructor whose <see cref="MelodySettingsAttribute.IsLive"/> is
/// <see langword="true"/>.
/// </summary>
/// <typeparam name="T">The record with the <see cref="MelodySettingsAttribute"/>.</typeparam>
public interface IUseSettings<T> where T : class
{
    /// <summary>Uses other values. The end of the task tells System that the service works with them now.</summary>
    /// <param name="settings">All values of the group, also those that are the same as before.</param>
    /// <param name="cancellationToken">Is cancelled when System does not wait any longer, or when the service stops.</param>
    /// <returns>A task that ends when the service uses the values, and not earlier.</returns>
    /// <remarks>
    /// <para>The method runs on the <see cref="ServiceContext.Loop"/> after the start of the service, and never twice at the same time. It has 10 seconds. The values are on trial then, until
    /// <see cref="ServiceContext.SettingsSaved"/> ends. When the trial fails, the method gets the old values in the same way. This also happens after an exception and after more than 10 seconds, so the
    /// method has to go back from a change that is only half done. When it does not use the old values either, System starts the service again with them.</para>
    /// <para>An exception means that the service cannot use the values. Whoever follows the change sees its message. It must not contain a password. The log has the exception type and stack, not the message.</para>
    /// <para>System starts the service again instead of this call when a password changes, because it sends a password only at the start.</para>
    /// </remarks>
    Task UseSettingsAsync(T settings, CancellationToken cancellationToken);
}
