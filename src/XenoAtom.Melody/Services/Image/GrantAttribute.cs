// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>
/// Says what a service of the image can get at most. A service gets what it asks for <b>and</b> what is granted here. The build of the image refuses a service that asks for more.
/// </summary>
/// <param name="id">The id of the service. Each service of the image needs exactly one grant.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class GrantAttribute(string id) : Attribute
{
    /// <summary>Gets the id of the service.</summary>
    public string Id { get; } = id;

    /// <summary>Gets or sets the id of the user and of the group under which the service runs, from 900 to 999. No other service has the same one.</summary>
    public int Uid { get; set; }

    /// <summary>Gets or sets the classes of devices. <c>input</c> and <c>disks</c> can be read, <c>input:write</c> and <c>disks:write</c> also written. The others are only complete: <c>gpu:write</c> and <c>display:write</c>.</summary>
    public string[] Devices { get; set; } = [];

    /// <summary>Gets or sets the privileges of the kernel.</summary>
    public KernelRight[] KernelRights { get; set; } = [];

    /// <summary>Gets or sets the programs of the image that the service can start, such as <c>mke2fs</c>. They have the rights of the service, and no others.</summary>
    public string[] Programs { get; set; } = [];

    /// <summary>
    /// Gets or sets the contracts of other services. <c>melody.time</c> is the contract with everything that is harmless, <c>melody.time/set</c> also has the permission <c>set</c>.
    /// Both are for all major versions of the contract: the service gets in each version only what it asks for there.
    /// <c>*</c> is every contract with every permission, which only a <see cref="DevelopmentImageAttribute">development image</see> can grant.
    /// </summary>
    public string[] Contracts { get; set; } = [];

    /// <summary>Gets or sets whether the service can use the network of the machine. <see cref="ListenPorts"/> includes it.</summary>
    public bool Network { get; set; }

    /// <summary>Gets or sets the TCP and UDP ports on which the service can listen.</summary>
    public int[] ListenPorts { get; set; } = [];

    /// <summary>Gets or sets whether the service gets the texts of the passwords in its settings, see <c>Secret</c>. An installed package or a version that the PC has deployed never gets them, whatever its name is.</summary>
    public bool Secrets { get; set; }

    /// <summary>Gets or sets the kinds of scopes that the service can create.</summary>
    public string[] CreateScopes { get; set; } = [];

    /// <summary>Gets or sets the memory in MiB. The default is 96.</summary>
    public int MemoryMiB { get; set; }

    /// <summary>Gets or sets the number of processes and threads. The default is 32.</summary>
    public int Processes { get; set; }

    /// <summary>Gets or sets the time of the processors in percent. One processor is 100, which is the default.</summary>
    public int CpuPercent { get; set; }

    /// <summary>Gets or sets the number of open files, connections included. The default is 512.</summary>
    public int OpenFiles { get; set; }
}
