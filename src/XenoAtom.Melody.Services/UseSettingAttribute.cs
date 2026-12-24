// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Declares something that can be set from outside of the service, such as the address of a server. The service reads it with <see cref="ServiceContext.GetSetting"/>.
/// After a change, the service starts again.
/// </summary>
/// <param name="name">The name: one word such as <c>servers</c>, with letters from <c>a</c> to <c>z</c>, digits and hyphens.</param>
/// <param name="description">What the setting does and what a value looks like, for the person who sets it.</param>
/// <remarks>Never put a secret in a setting. A client with <c>melody.services/read-settings</c> can read the values of all services.</remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class UseSettingAttribute(string name, string description) : Attribute
{
    /// <summary>Gets the name.</summary>
    public string Name { get; } = name;

    /// <summary>Gets what the setting does and what a value looks like.</summary>
    public string Description { get; } = description;

    /// <summary>Gets or sets the value when nobody sets one.</summary>
    public string? Default { get; set; }
}
