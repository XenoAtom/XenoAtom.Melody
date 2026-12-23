// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Capabilities;

/// <summary>What PID 1 or System grants to a process that it starts, whatever the process itself asks for.</summary>
public sealed class CapabilityGrant
{
    /// <summary>Creates a grant.</summary>
    /// <param name="componentId">The id of the component, which is also the start of the name of its control group.</param>
    /// <param name="generationId">The generation of the system that the component belongs to. It can be empty.</param>
    /// <param name="profile">The isolation of the process.</param>
    /// <param name="quota">The limits of the process.</param>
    /// <param name="requireLandlock">Whether the process may only start when the kernel can confine it. Only <see cref="IsolationProfile.System"/> can do without.</param>
    /// <param name="directories">The folders that the process may use, besides the files of its runtime.</param>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    public CapabilityGrant(
        string componentId,
        string generationId,
        IsolationProfile profile,
        ResourceQuota quota,
        bool requireLandlock,
        params IReadOnlyList<DirectoryGrant> directories)
    {
        ArgumentNullException.ThrowIfNull(componentId);
        ArgumentNullException.ThrowIfNull(generationId);
        ArgumentNullException.ThrowIfNull(quota);
        ArgumentNullException.ThrowIfNull(directories);
        ComponentId = componentId;
        GenerationId = generationId;
        Profile = profile;
        Quota = quota;
        RequireLandlock = requireLandlock;
        Directories = directories;
    }

    /// <summary>Gets the id of the component.</summary>
    public string ComponentId { get; }

    /// <summary>Gets the generation of the system that the component belongs to. It can be empty.</summary>
    public string GenerationId { get; }

    /// <summary>Gets the isolation of the process.</summary>
    public IsolationProfile Profile { get; }

    /// <summary>Gets the limits of the process.</summary>
    public ResourceQuota Quota { get; }

    /// <summary>Gets a value indicating whether the process may only start when the kernel can confine it.</summary>
    public bool RequireLandlock { get; }

    /// <summary>Gets the folders that the process may use.</summary>
    public IReadOnlyList<DirectoryGrant> Directories { get; }

    /// <summary>Checks the id of a component, which becomes a part of the names of files and control groups.</summary>
    /// <param name="componentId">The id.</param>
    /// <returns><see langword="true"/> when it has 1 to 128 characters, all of them ASCII letters, digits, <c>.</c>, <c>-</c> or <c>_</c>, and no <c>..</c>.</returns>
    public static bool IsValidComponentId(string? componentId)
    {
        if (string.IsNullOrEmpty(componentId) || componentId.Length > 128 || componentId == "." || componentId.Contains("..", StringComparison.Ordinal)) return false;
        foreach (char c in componentId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')) return false;
        }

        return true;
    }
}

/// <summary>The isolation of a process.</summary>
public enum IsolationProfile
{
    /// <summary>A service or an app: Landlock, seccomp, a user of its own, and nothing that was not granted.</summary>
    App = 0,

    /// <summary>A build without a network and without devices.</summary>
    BuildWorker = 1,

    /// <summary>System, or a service that PID 1 trusts.</summary>
    System = 2,
}

/// <summary>What a process may do in a folder that was granted to it.</summary>
[Flags]
public enum DirectoryRights : uint
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>Open and read files.</summary>
    Read = 1u << 0,

    /// <summary>Write files that exist.</summary>
    Write = 1u << 1,

    /// <summary>Create files and folders.</summary>
    Create = 1u << 2,

    /// <summary>Remove files and folders.</summary>
    Delete = 1u << 3,

    /// <summary>Execute files.</summary>
    Execute = 1u << 4,

    /// <summary>List the content of folders.</summary>
    List = 1u << 5,

    /// <summary>Read, write, create, remove and list, but not execute.</summary>
    ReadWrite = Read | Write | Create | Delete | List,
}

/// <summary>A folder that a process may use. No part of its path may be a link.</summary>
/// <param name="HostPath">The absolute path of the folder, which the process sees at the same place.</param>
/// <param name="Rights">What the process may do there.</param>
/// <param name="NoCrossMount">Whether to leave out what is mounted inside of the folder.</param>
public sealed record DirectoryGrant(string HostPath, DirectoryRights Rights, bool NoCrossMount = true);

/// <summary>The limits of a process and its children.</summary>
/// <param name="MemoryBytes">The memory of the control group in bytes.</param>
/// <param name="CpuQuotaPercent">The processor time in percent of one processor.</param>
/// <param name="MaxPids">The number of processes and threads.</param>
/// <param name="MaxOpenFiles">The number of open descriptors of each process.</param>
public sealed record ResourceQuota(long MemoryBytes, int CpuQuotaPercent, int MaxPids, int MaxOpenFiles)
{
    /// <summary>Gets the limits of an <see cref="IsolationProfile.App"/> when nothing else was chosen.</summary>
    public static ResourceQuota DefaultApp { get; } = new(256L * 1024 * 1024, 100, 64, 256);

    /// <summary>Gets the limits of an <see cref="IsolationProfile.BuildWorker"/>.</summary>
    public static ResourceQuota DefaultBuildWorker { get; } = new(1536L * 1024 * 1024, 200, 256, 1024);

    /// <summary>Gets the limits of System.</summary>
    public static ResourceQuota DefaultSystem { get; } = new(1024L * 1024 * 1024, 400, 256, 2048);
}
