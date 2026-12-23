// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Asks for a class of devices, for example <c>input</c>. The service sees no other device.</summary>
/// <param name="deviceClass">The class of the devices.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class UseDeviceAttribute(string deviceClass) : Attribute
{
    /// <summary>Gets the class of the devices.</summary>
    public string DeviceClass { get; } = deviceClass;

    /// <summary>Gets or sets whether the service also writes to the devices. The default is <see langword="false"/>, which the classes <c>gpu</c> and <c>display</c> do not allow.</summary>
    public bool ReadWrite { get; set; }
}
