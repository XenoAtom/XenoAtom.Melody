// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Asks for the network of the machine. Without this attribute a service has none, not even to itself.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, Inherited = false)]
public sealed class UseNetworkAttribute : Attribute
{
    /// <summary>Gets or sets the TCP and UDP ports on which the service listens. The default is none: it can only connect to others.</summary>
    public int[] Listen { get; set; } = [];
}
