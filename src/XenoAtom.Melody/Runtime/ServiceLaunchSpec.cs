// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;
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

    /// <summary>
    /// Gets the version of the shared framework <c>XenoAtom.Melody.App</c> that the service runs with, or <see langword="null"/> for the highest one. An installed package names the framework
    /// without a version, and the machine has two of them while a generation from the PC runs.
    /// </summary>
    internal string? FrameworkVersion { get; init; }

    /// <summary>Gets what the service asked for and the image grants. The sandbox gives exactly this.</summary>
    internal required ServiceRights Rights { get; init; }

    /// <summary>Gets the end of the control connection for the service. The caller keeps it, and closes it after the start.</summary>
    internal required OwnedFd Control { get; init; }

    /// <summary>Gets the socket for log messages, or <see langword="null"/> when nobody would read it. The caller keeps it, and closes it after the start.</summary>
    internal OwnedFd? Log { get; init; }

    /// <summary>
    /// Gets whether the error output of the service goes to the kernel log, and not to <c>/dev/null</c>. This is only for the log service: nobody else could tell why the messages of all others are
    /// not stored. Any other service could fill the kernel log, or write there in the name of System.
    /// </summary>
    internal bool WritesErrorsToKernelLog { get; init; }

    /// <summary>
    /// Gets the name of the cgroup: <c>system/&lt;service&gt;</c>, or with <see cref="OutlivesParent"/> <c>&lt;service&gt;-&lt;number&gt;</c>.
    /// The processes of the previous instance that are left in it are killed first. The reporter of crashes reads the service from this name.
    /// </summary>
    internal required string Group { get; init; }

    /// <summary>Gets variables that <see cref="EnvironmentAllowlist"/> allows. The ones that the sandbox sets by itself win.</summary>
    internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// Gets what development opens in the sandbox, or <see langword="null"/> for every normal start. It is no right, so no manifest and no image can have it: only the paired PC asks for it, for one
    /// start.
    /// </summary>
    internal DevelopmentLaunch? Development { get; init; }

    /// <summary>
    /// Gets whether the service keeps running when System ends or lets go of it, until it ends by itself. Its group is then beneath
    /// <see cref="CgroupManager.LastCgroupRoot"/>, where PID 1 waits for it.
    /// </summary>
    internal bool OutlivesParent { get; init; }
}
