// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Security;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Runtime;

// The sandbox of a service. Only System starts services: PID 1 must not call anything in this file, so that it is not part of its program.
public sealed partial class ComponentSupervisor
{
    /// <summary>The descriptor of the control connection in the process of a service.</summary>
    internal const int ServiceControlFd = 3;

    /// <summary>The descriptor of the socket for log messages in the process of a service.</summary>
    internal const int ServiceLogFd = 4;

    private const string DotnetRoot = "/usr/dotnet";
    private const string TemporaryDirectory = "/tmp";
    private const string ServicesDirectory = "/melody/services";

    // The caller must not wait for long. What the kernel cannot end in this time hangs in a driver, and the start fails.
    private static readonly TimeSpan s_previousInstanceTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>Gets the groups of the services with <see cref="ServiceLaunchSpec.OutlivesParent"/>.</summary>
    internal CgroupManager LastCgroups { get; init; } = new(CgroupManager.LastCgroupRoot);

    /// <summary>Gets the directory with one directory for each service that keeps state.</summary>
    internal string StateRoot { get; init; } = "/melody/state";

    /// <summary>
    /// Starts the process of a service with exactly its rights. It has an unprivileged user of its own, and sees only its folder as
    /// <c>/melody/services/&lt;id&gt;</c>, .NET, a private <c>/tmp</c>, a folder for a crash report, and its state directory, its devices and its programs if it has them. Its descriptors are <c>/dev/null</c> as 0 to 2,
    /// <see cref="ServiceControlFd"/> and <see cref="ServiceLogFd"/>. This returns when the program was started, not when the service is ready.
    /// </summary>
    /// <param name="spec">The service.</param>
    /// <returns>The process. The service tells on its control connection when it is ready.</returns>
    /// <exception cref="ArgumentException">A name or a path is not valid, a right is unknown, or a device that is always to write is only to read.</exception>
    /// <exception cref="PlatformNotSupportedException">The kernel cannot confine the service.</exception>
    /// <exception cref="TimeoutException">Processes of the previous instance cannot be ended.</exception>
    /// <exception cref="LinuxException">The kernel refused a step, or the folder, the state directory or a program cannot be opened without a link.</exception>
    /// <exception cref="IOException">The cgroup cannot be set up.</exception>
    /// <exception cref="UnauthorizedAccessException">The user is root, the state directory belongs to somebody else, or a variable is not allowed.</exception>
    internal SupervisedProcess StartService(ServiceLaunchSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) throw new PlatformNotSupportedException("Starting a service requires a supported 64-bit Linux host.");
        // The id is also the name of the state directory.
        if (!ServiceName.IsValid(spec.Id)) throw new ArgumentException($"'{spec.Id}' is not the id of a service.", nameof(spec));
        // The two views of the image are the same inode, and a Landlock rule for it would open everything beneath the other one too.
        if (!spec.Folder.StartsWith('/') || Path.GetFullPath(spec.Folder) != spec.Folder || ComponentFileView.IsBeneath(RootFileSystem.ImagePath, spec.Folder.TrimEnd('/'))) throw new ArgumentException($"'{spec.Folder}' is not the folder of a service.", nameof(spec));
        if (Path.GetFileName(spec.Entry) != spec.Entry || !spec.Entry.EndsWith(".dll", StringComparison.Ordinal)) throw new ArgumentException($"'{spec.Entry}' is not the file name of an assembly.", nameof(spec));
        ThrowIfLandlockUnsupported(spec.Id);

        ServiceRights rights = spec.Rights;
        DeviceClass[] devices = [.. rights.Devices.Select(static device => DeviceClass.Find(device.Class) ?? throw new ArgumentException($"The class of devices '{device.Class}' is unknown."))];
        ComponentLaunchSpec component = CreateComponentSpec(spec);
        CgroupManager groups = spec.OutlivesParent ? LastCgroups : _cgroupManager;
        string cgroupPath = groups.GetCgroupPath(spec.Group);
        OwnedFd? cgroupFd = null;
        OwnedFd? nullDevice = null;
        OwnedFd? kernelLog = null;
        OwnedFd? reports = null;
        SandboxAccess? access = null;
        NetworkNamespace? network = null;
        ComponentFileView? files = null;
        var mounts = new List<ViewMount>();
        SpawnResult? child = null;
        try
        {
            // The group stays from one process to the next. What an earlier one has used and somebody still holds, such as a file in memory
            // that System keeps for the service, counts for the limit of the next one.
            groups.KillCgroup(cgroupPath, s_previousInstanceTimeout);
            groups.CreateAndConfigureCgroup(spec.Group, component.Grant.Quota, out cgroupFd);
            long memoryKills = CgroupManager.CountMemoryKills(cgroupPath);
            using FdPin cgroup = cgroupFd!.Pin();

            AddServiceMounts(spec, devices, mounts);
            reports = AddReportFolder(rights.UserId, mounts);
            if (spec.Development is not null) access = OpenDevelopment(spec, mounts, out network);
            ushort hotReloadPort = access?.HotReloadPort ?? 0;
            files = ComponentFileView.Create(component, cgroup.Fd, mounts, rights.Network, hotReloadPort);
            nullDevice = OpenNullDevice();
            if (spec.WritesErrorsToKernelLog) KernelLog.OpenWriter().TryGetValue(out kernelLog);

            using FdPin ruleset = files.LandlockRuleset.Pin();
            using FdPin mountNamespace = files.MountNamespace.Pin();
            using FdPin nothing = nullDevice.Pin();
            using FdPin control = spec.Control.Pin();
            using FdPin? log = spec.Log?.Pin();
            using FdPin? errors = kernelLog?.Pin();
            var descriptors = new List<FdMapping> { new(nothing.Fd, 0), new(nothing.Fd, 1), new((errors ?? nothing).Fd, 2), new(control.Fd, ServiceControlFd) };
            if (log is not null) descriptors.Add(new(log.Fd, ServiceLogFd));

            SpawnOptions options = BuildSpawnOptionsCore(component, LinuxRuntimeInfo.CurrentArchitecture, cgroup.Fd, ruleset.Fd, mountNamespace.Fd, component.Environment, descriptors);
            options.KeepCapabilitiesMask = KernelRights.GetCapabilities(rights.Kernel);
            options.SupplementaryGroups = [.. devices.SelectMany(static device => device.Groups).Distinct()];
            options.SeccompFilter = SeccompProfiles.BuildServiceProfile(LinuxRuntimeInfo.CurrentArchitecture, rights, spec.Development);
            options.Environment = BuildServiceEnvironment(spec, hotReloadPort);

            // The process gets the network of the thread that starts it: the one of the machine, or the empty one that exists already.
            if (rights.Network is not null || network is not null) options.CloneFlags &= ~CloneFlags.NewNet;

            child = network is null ? SpawnOrThrow(options) : network.Run(() => SpawnOrThrow(options));
            return new SupervisedProcess(spec.Id, spec.Environment.GetValueOrDefault("MELODY_GENERATION", string.Empty), child.Pid, child.PidFd, cgroupPath, groups) { MemoryKillsBefore = memoryKills, ReportFolder = reports, SandboxAccess = access };
        }
        catch
        {
            child?.Dispose();
            reports?.Dispose();
            access?.Dispose();
            throw;
        }
        finally
        {
            foreach (ViewMount mount in mounts) mount.Tree.Dispose();
            files?.Dispose();
            network?.Dispose();
            nullDevice?.Dispose();
            kernelLog?.Dispose();
            cgroupFd?.Dispose();
        }
    }

    // What a service has in common with every confined component. Its own rights are added where they are needed.
    internal static ComponentLaunchSpec CreateComponentSpec(ServiceLaunchSpec spec)
    {
        ResourceLimits limits = spec.Rights.Limits;
        var quota = new ResourceQuota(limits.MemoryMiB!.Value * 1024L * 1024L, limits.CpuPercent!.Value, limits.Processes!.Value, limits.OpenFiles!.Value);
        string folder = GetServiceFolder(spec);
        const string Program = DotnetRoot + "/dotnet";
        return new ComponentLaunchSpec
        {
            Grant = new CapabilityGrant(spec.Id, string.Empty, IsolationProfile.App, quota, requireLandlock: true),
            ExecutablePath = Program,
            Arguments = spec.FrameworkVersion is { } version ? [Program, "exec", "--fx-version", version, $"{folder}/{spec.Entry}"] : [Program, $"{folder}/{spec.Entry}"],
            Environment = CreateServiceVariables(spec),
            Uid = spec.Rights.UserId,
            Gid = spec.Rights.UserId,
            WorkingDirectory = folder,
            OutlivesParent = spec.OutlivesParent,
        };
    }

    private static Dictionary<string, string> CreateServiceVariables(ServiceLaunchSpec spec)
    {
        var variables = new Dictionary<string, string>(spec.Environment, StringComparer.Ordinal)
        {
            ["DOTNET_ROOT"] = DotnetRoot,
            ["HOME"] = TemporaryDirectory,
            ["TMPDIR"] = TemporaryDirectory,
            ["MELODY_COMPONENT"] = spec.Id,
        };
        DotnetCrashFiles.AddVariables(variables, DotnetCrashFiles.ServiceFolder);
        variables.Remove(LogServiceWriter.SocketEnvironmentVariable);
        if (spec.Log is not null) variables[LogServiceWriter.SocketEnvironmentVariable] = ServiceLogFd.ToString(CultureInfo.InvariantCulture);
        return variables;
    }

    /// <summary>Gets the path of the folder in the process of the service.</summary>
    private static string GetServiceFolder(ServiceLaunchSpec spec) => $"{ServicesDirectory}/{spec.Id}";

    private void AddServiceMounts(ServiceLaunchSpec spec, DeviceClass[] devices, List<ViewMount> mounts)
    {
        ServiceRights rights = spec.Rights;
        LandlockAccessFs readWrite = MapDirectoryRightsToLandlock(DirectoryRights.ReadWrite);

        // The folder has the same path in every generation. In the image it is beneath the second view of the root, which no component may name.
        using (OwnedFd folder = OpenWithoutLinks(spec.Folder, OpenFlags.Path | OpenFlags.Directory).ThrowIfError($"open '{spec.Folder}'"))
        using (FdLease lease = folder.Borrow())
        {
            mounts.Add(new ViewMount(GetServiceFolder(spec), ComponentFileView.CloneTree(lease.Fd, spec.Folder, recursive: false),
                MapDirectoryRightsToLandlock(DirectoryRights.Read | DirectoryRights.List | DirectoryRights.Execute)));
        }

        mounts.Add(new ViewMount(TemporaryDirectory, CreateTemporaryFiles(rights), readWrite));

        if (rights.State)
        {
            // The mount comes from the descriptor that was checked. A second lookup of the path could find something else.
            string path = $"{StateRoot}/{spec.Id}";
            using OwnedFd directory = PrivateDirectory.OpenOrCreate(path, rights.UserId, rights.UserId);
            using FdLease lease = directory.Borrow();
            mounts.Add(new ViewMount(path, ComponentFileView.CloneTree(lease.Fd, path, recursive: false), readWrite));
        }

        if (rights.Network is not null)
        {
            // Every service with a network sees who answers names, and only the one that manages the network writes it.
            bool isManager = rights.Kernel.Contains(KernelRight.ManageNetwork);
            using OwnedFd directory = ServiceNetwork.OpenDirectory(isManager ? rights.UserId : null);
            using FdLease lease = directory.Borrow();
            mounts.Add(new ViewMount(ServiceNetwork.DirectoryPath, ComponentFileView.CloneTree(lease.Fd, ServiceNetwork.DirectoryPath, recursive: false),
                isManager ? readWrite : LandlockAccessFs.ReadFile | LandlockAccessFs.ReadDir));
        }

        IEnumerable<KernelRightDirectory> descriptions = devices.SelectMany(static device => device.Descriptions.Concat(device.FindDescriptions())).Distinct().Select(static path => new KernelRightDirectory(path));
        foreach (KernelRightDirectory shown in rights.Kernel.Distinct().SelectMany(static right => KernelRights.Get(right).Directories).Concat(descriptions))
        {
            LinuxResult<OwnedFd> opened = OpenWithoutLinks(shown.Path, OpenFlags.ReadOnly | OpenFlags.Directory);
            if (opened.IsError && opened.Error == LinuxError.NoSuchFileOrDirectory) continue;
            using OwnedFd directory = opened.ThrowIfError($"open '{shown.Path}'");
            using FdLease lease = directory.Borrow();
            if (shown.IsForGroup)
            {
                // Without its file system, it is an empty folder that nobody can change.
                LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out StatxBuffer stat).ThrowIfError($"read the attributes of '{shown.Path}'");
                if ((stat.Attributes & StatxAttributes.MountRoot) == 0) continue;
                LinuxFs.Fchown(lease.Fd, 0, rights.UserId).ThrowIfError($"set the group of '{shown.Path}'");
                LinuxFs.Fchmod(lease.Fd, 0x1F8 /* 0770 */).ThrowIfError($"set the mode of '{shown.Path}'");
            }

            mounts.Add(new ViewMount(shown.Path, ComponentFileView.CloneTree(lease.Fd, shown.Path, recursive: false), shown.Access));
        }

        foreach (string name in rights.Programs)
        {
            // What it can do follows from the sandbox. Only root can change the image, so nobody else can put another program in its place.
            string path = $"/sbin/{name}";
            using OwnedFd program = OpenWithoutLinks(path, OpenFlags.Path).ThrowIfError($"open the program '{path}' of the image");
            using FdLease lease = program.Borrow();
            mounts.Add(new ViewMount(path, ComponentFileView.CloneTree(lease.Fd, path, recursive: false), LandlockAccessFs.ReadFile | LandlockAccessFs.Execute) { IsFile = true });
        }

        AddDevices(rights, devices, mounts);
    }

    /// <summary>Creates a file system in memory for the temporary files of a service.</summary>
    private static OwnedFd CreateTemporaryFiles(ServiceRights rights)
    {
        // Its pages count as memory of the service. With half of the limit, a full one is an error for the service and not its end.
        long size = rights.Limits.MemoryMiB!.Value * 1024L * 1024L / 2;
        string user = rights.UserId.ToString(CultureInfo.InvariantCulture);
        return ComponentFileView.CreateFileSystem("tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev | MountAttrFlags.NoExec,
            ("mode", "0700"), ("uid", user), ("gid", user), ("size", size.ToString(CultureInfo.InvariantCulture)));
    }

    /// <summary>Opens the root of a file system that System has just created, to read it after the process and its view have gone.</summary>
    private static OwnedFd OpenRoot(OwnedFd tree, string operation)
    {
        using FdLease lease = tree.Borrow();
        return LinuxFs.OpenAt2(lease.Fd, "."u8, OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec)).ThrowIfError(operation);
    }

    /// <summary>Adds the folder for the report that .NET writes when the process crashes. It is a file system of its own, so System can read it after the process and its view have gone.</summary>
    /// <returns>The folder, open to read.</returns>
    private static OwnedFd AddReportFolder(uint userId, List<ViewMount> mounts)
    {
        string user = userId.ToString(CultureInfo.InvariantCulture);
        OwnedFd tree = ComponentFileView.CreateFileSystem("tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev | MountAttrFlags.NoExec,
            ("mode", "0700"), ("uid", user), ("gid", user), ("size", "1048576"), ("nr_inodes", "64"));
        mounts.Add(new ViewMount(DotnetCrashFiles.ServiceFolder, tree, MapDirectoryRightsToLandlock(DirectoryRights.ReadWrite)));
        return OpenRoot(tree, "open the folder for crash reports");
    }

    private static void AddDevices(ServiceRights rights, DeviceClass[] devices, List<ViewMount> mounts)
    {
        // The directory of a class can be the one of another, or contain it. The groups of the service then decide which files it can open, but Landlock knows only one
        // access for all of them, also for the devices that appear later. More than what was granted is never the answer.
        for (int i = 0; i < devices.Length; i++)
        {
            for (int j = 0; j < devices.Length; j++)
            {
                if (rights.Devices[i].ReadWrite && !rights.Devices[j].ReadWrite && $"{devices[j].Path}/".StartsWith($"{devices[i].Path}/", StringComparison.Ordinal))
                    throw new ArgumentException($"The service can write to the devices '{devices[i].Name}', and so also to those of '{devices[j].Name}', which are in the same directory. It needs the same access to both.");
            }
        }

        for (int i = 0; i < devices.Length; i++)
        {
            if (devices[i].IsAlwaysWritten && !rights.Devices[i].ReadWrite) throw new ArgumentException($"The class of devices '{devices[i].Name}' cannot only be read.");

            LandlockAccessFs access = LandlockAccessFs.ReadFile | LandlockAccessFs.ReadDir | LandlockAccessFs.IoctlDev | (rights.Devices[i].ReadWrite ? LandlockAccessFs.WriteFile : LandlockAccessFs.None);
            string path = devices[i].Path;
            if (mounts.Find(mount => mount.Path == path) is { } other)
            {
                if (other.HasDevices) continue;
                throw new ArgumentException($"A service that manages the devices cannot also open those of the class '{devices[i].Name}'.");
            }

            using OwnedFd directory = devices[i].OpenDirectory();
            using FdLease lease = directory.Borrow();
            mounts.Add(new ViewMount(path, ComponentFileView.CloneTree(lease.Fd, path, recursive: false), access) { HasDevices = true });
        }
    }

    private static LinuxResult<OwnedFd> OpenWithoutLinks(string path, OpenFlags flags)
    {
        var how = OpenHow.Create(flags | OpenFlags.CloExec, resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
    }
}

/// <summary>The network settings that the sandbox of a service relies on.</summary>
internal static class ServiceNetwork
{
    /// <summary>The directory that every service with a network sees. The one that manages the network writes <c>resolv.conf</c> into it, and <c>/etc/resolv.conf</c> of the image is a link to that file.</summary>
    internal const string DirectoryPath = "/run/melody/network";

    /// <summary>Opens <see cref="DirectoryPath"/>, and creates it when it does not exist: a service can start before the one that writes the files.</summary>
    /// <param name="owner">The user of the service that manages the network, which gets the directory, or <see langword="null"/> to leave the owner as it is.</param>
    /// <exception cref="LinuxException">The directory cannot be created, or a link is in its place.</exception>
    /// <exception cref="UnauthorizedAccessException">The directory belongs to another user.</exception>
    internal static OwnedFd OpenDirectory(uint? owner)
    {
        using OwnedFd parent = PrivateDirectory.OpenOrCreate(Path.GetDirectoryName(DirectoryPath)!);
        using FdLease parentLease = parent.Borrow();
        ReadOnlySpan<byte> name = "network"u8;
        LinuxResult created = LinuxFs.MkdirAt(parentLease.Fd, name, 0x1ED); // 0755
        if (created.IsError && created.Error != LinuxError.FileExists) created.ThrowIfError($"create {DirectoryPath}");

        var how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec, resolve: ResolveFlags.Beneath | ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        OwnedFd directory = LinuxFs.OpenAt2(parentLease.Fd, name, in how).ThrowIfError($"open {DirectoryPath}");
        try
        {
            if (owner is { } user)
            {
                using FdLease lease = directory.Borrow();
                LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.BasicStats, out var stat).ThrowIfError($"stat {DirectoryPath}");
                if (stat.Uid != 0 && stat.Uid != user) throw new UnauthorizedAccessException($"{DirectoryPath} belongs to the user {stat.Uid}.");
                LinuxFs.Fchown(lease.Fd, user, user).ThrowIfError($"set the owner of {DirectoryPath}");
            }
            return directory;
        }
        catch
        {
            directory.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Lets a process without capabilities open a port below 1024. System calls it once, before it starts the first service: from then on
    /// only the ports that the image grants decide, and not their number.
    /// </summary>
    /// <exception cref="IOException">The kernel refused the setting.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller is not root, or <c>/proc/sys</c> is read-only.</exception>
    internal static void AllowLowPorts() => File.WriteAllText("/proc/sys/net/ipv4/ip_unprivileged_port_start", "0"); // Also for IPv6.

    /// <summary>
    /// Keeps a process without <c>CAP_NET_ADMIN</c> from making the send buffer of a socket larger than the kernel makes it by default. What waits in it counts for the memory of the process that sends, but a client
    /// creates both ends of its connections. Since Linux 6.18 it could give the end of the service 8 MiB, and end the service with a few connections. System calls it once, before it starts the first service.
    /// </summary>
    /// <exception cref="IOException">The kernel refused the setting.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller is not root, or <c>/proc/sys</c> is read-only.</exception>
    internal static void LimitSendBuffers() => File.WriteAllText("/proc/sys/net/core/wmem_max", "106496"); // The kernel doubles it to 212992, which is wmem_default.
}
