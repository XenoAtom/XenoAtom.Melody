// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Says what a <see cref="Secret"/> is for: the settings beside it that name the other side, such as the name of a network and the kind of its protection. System keeps a password only together with these
/// values. It refuses a change of one of them, unless a person sets the password again in the same change, or sets it to <see langword="null"/>. So nobody can lead the password of one network to another one.
/// </summary>
/// <param name="names">The names of the properties in C#, at least one, such as <c>nameof(Ssid)</c>. They are in the same record. None of them is a <see cref="Secret"/> or a dictionary, and none has a <see cref="ReplacedByAttribute"/> or replaces another one.</param>
/// <example>
/// <code>
/// /// &lt;summary&gt;The password of the network.&lt;/summary&gt;
/// [StringLength(63, MinimumLength = 8), BelongsTo(nameof(Ssid), nameof(Security))]
/// public Secret? Password { get; init; }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter)]
public sealed class BelongsToAttribute([JsonRpcSchemaKeyword("x-belongs-to", IsPropertyName = true)] params string[] names) : Attribute
{
    /// <summary>Gets the names of the properties.</summary>
    public string[] Names { get; } = names;
}
