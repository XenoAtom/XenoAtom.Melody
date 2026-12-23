// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Runtime;

/// <summary>What <see cref="ComponentSupervisor.StartService"/> needs to start the process of a service.</summary>
internal sealed class ServiceLaunchSpec
{
    /// <summary>Gets the id of the service.</summary>
    internal required string Id { get; init; }

    /// <summary>
    /// Gets the folder of the service in the generation. No part of the path can be a link. The service can read and execute the files in
    /// it, and finds them in <c>/melody/services/&lt;id&gt;</c>.
    /// </summary>
    internal required string Folder { get; init; }

    /// <summary>Gets the file name of the assembly to start, in <see cref="Folder"/>.</summary>
    internal required string Entry { get; init; }

    /// <summary>Gets what the service asked for and the image grants. The sandbox gives exactly this.</summary>
    internal required ServiceRights Rights { get; init; }

    /// <summary>Gets the end of the control connection for the service. The caller keeps it, and closes it after the start.</summary>
    internal required OwnedFd Control { get; init; }

    /// <summary>Gets the socket for log messages, or <see langword="null"/> for the service that receives them: it writes its errors to the kernel log. The caller keeps it, and closes it after the start.</summary>
    internal OwnedFd? Log { get; init; }

    /// <summary>
    /// Gets the name of the cgroup: <c>system/&lt;service&gt;</c>, or with <see cref="OutlivesParent"/> <c>&lt;service&gt;-&lt;number&gt;</c>.
    /// A group of this name that is left from the previous instance is removed, with the processes in it. The reporter of crashes reads the service from this name.
    /// </summary>
    internal required string Group { get; init; }

    /// <summary>Gets variables that <see cref="EnvironmentAllowlist"/> allows. The ones that the sandbox sets by itself win.</summary>
    internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Gets whether the service keeps running when System ends or lets go of it, until it ends by itself. Its group is then beneath
    /// <see cref="CgroupManager.LastCgroupRoot"/>, where PID 1 waits for it.
    /// </summary>
    internal bool OutlivesParent { get; init; }
}
