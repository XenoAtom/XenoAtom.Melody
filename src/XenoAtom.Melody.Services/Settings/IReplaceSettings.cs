// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Converts the values of old settings to the newer ones that replace them. A record with a <see cref="MelodySettingsAttribute"/> implements it when one of its settings has a <see cref="ReplacedByAttribute"/>.
/// </summary>
/// <typeparam name="T">The record itself.</typeparam>
public interface IReplaceSettings<T> where T : class, IReplaceSettings<T>
{
    /// <summary>Converts the values of the old settings. System asks when it finds one of them, for example after an update of the service, and it never writes the result into a file.</summary>
    /// <param name="old">The old settings that a newer one replaces, as far as somebody has set them. All other settings have their default.</param>
    /// <returns>A record with the newer setting. System looks at nothing else in it.</returns>
    /// <remarks>
    /// <para>When several newer settings replace old ones, System asks for each of them on its own.</para>
    /// <para>
    /// The types, the limits and the formats of the old values are right, and System checks those of the result. <see cref="ICheckSettings.Check"/> runs after it, with the newer settings only.
    /// The method looks only at the values: it uses no file, no network and no clock, and it is fast.
    /// </para>
    /// <para>An exception means that these values cannot be converted. The service then starts without them.</para>
    /// </remarks>
    static abstract T Replace(T old);
}
