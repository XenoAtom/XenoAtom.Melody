// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Sets a value for a service of the image, instead of the default of the service. The machine itself can still have another one.</summary>
/// <param name="service">The id of the service.</param>
/// <param name="name">The name of the setting. The service declares it with <c>[UseSetting]</c>.</param>
/// <param name="value">The value. Everybody who can list the services can read it, so it must not be a secret.</param>
/// <remarks>When there are several ones for the same setting, the last one counts. So an image can change the one that it extends.</remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class SettingAttribute(string service, string name, string value) : Attribute
{
    /// <summary>Gets the id of the service.</summary>
    public string Service { get; } = service;

    /// <summary>Gets the name of the setting.</summary>
    public string Name { get; } = name;

    /// <summary>Gets the value.</summary>
    public string Value { get; } = value;
}
