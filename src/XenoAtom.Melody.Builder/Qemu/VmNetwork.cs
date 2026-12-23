// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Builder.Qemu;

/// <summary>
/// What a virtual machine reaches through its network card.
/// </summary>
public enum VmNetwork
{
    /// <summary>
    /// The machine has no network card.
    /// </summary>
    None,

    /// <summary>
    /// QEMU gives the machine an address, and this PC reaches its forwarded ports. The machine itself reaches nothing outside.
    /// </summary>
    PcOnly,

    /// <summary>
    /// As <see cref="PcOnly"/>, and the machine reaches what this PC reaches. The PC is <c>10.0.2.2</c>, also for programs that listen only on its <c>127.0.0.1</c>.
    /// </summary>
    Full,

    /// <summary>
    /// The card has a cable whose other end is a program on this PC. There is no router and no other machine, except what that program answers.
    /// </summary>
    Wire,
}

/// <summary>
/// A TCP port of a virtual machine that programs on this PC reach.
/// </summary>
/// <param name="PcPort">The port on <c>127.0.0.1</c> of this PC.</param>
/// <param name="VmPort">The port of the machine.</param>
public readonly record struct ForwardedPort(int PcPort, int VmPort)
{
    /// <summary>
    /// Gets the IPv4 address of the machine, or <see langword="null"/> for the one that QEMU gives it with DHCP.
    /// </summary>
    public string? VmAddress { get; init; }
}
