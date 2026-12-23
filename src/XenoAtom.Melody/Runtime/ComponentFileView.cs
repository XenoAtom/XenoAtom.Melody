// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Security;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Runtime;

/// <summary>A directory or a file of the view that was opened and checked before.</summary>
/// <param name="Path">Its path in the view. System decides it, so it can also take the place of a private file system, or contain one.</param>
/// <param name="Tree">The detached mount.</param>
/// <param name="Access">What Landlock allows beneath it. The options of the mount follow from it.</param>
internal sealed record ViewMount(string Path, OwnedFd Tree, LandlockAccessFs Access)
{
    /// <summary>Gets whether its device files can be opened.</summary>
    internal bool HasDevices { get; init; }

    /// <summary>Gets whether it is a file.</summary>
    internal bool IsFile { get; init; }
}

/// <summary>
/// The files of one confined component: a mount namespace that contains only what its launch specification lists, and the
/// Landlock ruleset for the same entries. Both come from one pass over one list, so they cannot differ.
/// </summary>
/// <remarks>
/// The view is a tree of detached mounts, copied into a new namespace once it is complete. It is never attached to the
/// namespace of the supervisor, and the namespace lives only as long as its descriptor and the processes in it: there is
/// nothing to unmount when a component ends, does not start, or loses its supervisor.
/// </remarks>
internal sealed class ComponentFileView : IDisposable
{
    private const string ProcPath = "/proc";
    private const string CgroupPath = "/sys/fs/cgroup";
    private const LandlockAccessFs ReadAccess = LandlockAccessFs.ReadFile | LandlockAccessFs.ReadDir | LandlockAccessFs.Execute;

    private OwnedFd? _tree;

    private ComponentFileView(OwnedFd mountNamespace, OwnedFd landlockRuleset, OwnedFd tree)
    {
        MountNamespace = mountNamespace;
        LandlockRuleset = landlockRuleset;
        _tree = tree;
    }

    /// <summary>Gets the mount namespace that the component joins.</summary>
    public OwnedFd MountNamespace { get; }

    /// <summary>Gets the ruleset that the component enforces on itself.</summary>
    public OwnedFd LandlockRuleset { get; }

    /// <summary>
    /// Gives the mounts from which the namespace was copied to the caller, for <see cref="CreateNamespace(BorrowedFd, IReadOnlyList{ViewMount})"/>. They are there once, and mounted nowhere. While they
    /// are open, they keep the file systems of the component.
    /// </summary>
    /// <exception cref="InvalidOperationException">Somebody has them already.</exception>
    internal OwnedFd TakeTree() => Interlocked.Exchange(ref _tree, null) ?? throw new InvalidOperationException("The mounts of the view were taken already.");

    /// <summary>Builds the view of <paramref name="spec"/>.</summary>
    /// <param name="spec">The launch specification. Missing runtime paths are skipped; granted directories must exist.</param>
    /// <param name="cgroupFd">The same cgroup directory as for <c>CLONE_INTO_CGROUP</c>, required for <c>/sys/fs/cgroup</c>.</param>
    /// <param name="mounts">What a service has besides the specification. The view closes the descriptors.</param>
    /// <param name="network">The access of a service to the network of the machine, or <see langword="null"/> for a component without network.</param>
    /// <param name="hotReloadPort">The port to which a component without network can connect, for Hot Reload during development, or 0 for none.</param>
    /// <exception cref="ArgumentException">A path is relative or would include a reserved system view.</exception>
    /// <exception cref="LinuxException">A path could not be opened, or the kernel refused a mount or a rule.</exception>
    /// <exception cref="IOException">A nested runtime link changed during setup.</exception>
    /// <exception cref="PlatformNotSupportedException">The kernel cannot create a mount namespace from a tree (Linux 7.0).</exception>
    public static ComponentFileView Create(ComponentLaunchSpec spec, BorrowedFd cgroupFd, IReadOnlyList<ViewMount>? mounts = null, NetworkRequest? network = null, ushort hotReloadPort = 0)
    {
        ArgumentNullException.ThrowIfNull(spec);

        // Ordinal order puts a directory before what is beneath it, which is then mounted over it.
        var entries = new SortedDictionary<string, Entry>(StringComparer.Ordinal);
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        OwnedFd? ruleset = null;
        OwnedFd? tree = null;
        try
        {
            // Open a granted directory just once and never through a link. A second name for the same path
            // can add rights but must not extend them to submounts excluded by another grant.
            foreach (var group in spec.Grant.Directories.Values.GroupBy(static grant => Normalize(grant.HostPath), StringComparer.Ordinal))
            {
                LandlockAccessFs access = LandlockAccessFs.None;
                bool recursive = true;
                foreach (ResolvedDirectoryGrant grant in group)
                {
                    access |= ComponentSupervisor.MapDirectoryRightsToLandlock(grant.Rights);
                    recursive &= !grant.NoCrossMount;
                }
                if (access == LandlockAccessFs.None) continue;

                string path = group.Key;
                using OwnedFd source = OpenSource(path, OpenFlags.Directory).ThrowIfError($"open granted directory '{path}'");
                using FdLease lease = source.Borrow();
                entries.Add(path, new Entry(CloneTree(lease.Fd, path, recursive), FileKind.Directory, access));
            }

            foreach (ViewMount mount in mounts ?? [])
            {
                entries.Add(mount.Path, new Entry(mount));
            }

            foreach (string path in spec.ReadOnlyRuntimePaths)
            {
                if (!string.IsNullOrWhiteSpace(path)) AddRuntimePath(entries, links, Normalize(path, runtime: true), cgroupFd);
            }

            ruleset = CreateRuleset(network, hotReloadPort);
            tree = CreateTree(entries, links, ruleset);
            using FdLease treeLease = tree.Borrow();
            return new ComponentFileView(CopyToNamespace(treeLease.Fd), ruleset, tree);
        }
        catch
        {
            ruleset?.Dispose();
            tree?.Dispose();
            throw;
        }
        finally
        {
            foreach (Entry entry in entries.Values) entry.Tree.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        MountNamespace.Dispose();
        LandlockRuleset.Dispose();
        Interlocked.Exchange(ref _tree, null)?.Dispose();
    }

    /// <summary>
    /// Creates another namespace with the same file systems as a component, and some more. The component does not see those, except their empty folders. No Landlock ruleset belongs to it.
    /// </summary>
    /// <param name="tree">The mounts of the component, from <see cref="TakeTree"/>.</param>
    /// <param name="added">What is only in the new namespace. No path is in the view already, or beneath a mount of it. The caller closes the descriptors.</param>
    /// <returns>The namespace.</returns>
    /// <exception cref="LinuxException">The kernel refused a mount.</exception>
    /// <exception cref="PlatformNotSupportedException">The kernel cannot create a mount namespace from a tree (Linux 7.0).</exception>
    internal static OwnedFd CreateNamespace(BorrowedFd tree, IReadOnlyList<ViewMount> added)
    {
        using OwnedFd root = CloneTree(tree, "the view", recursive: true);
        using FdLease rootLease = root.Borrow();
        var open = new MountAttr { AttrClr = MountAttrFlags.ReadOnly };
        LinuxFs.MountSetAttr(rootLease.Fd, [], (uint)OpenTreeFlags.EmptyPath, in open).ThrowIfError("open the root of the view");
        foreach (ViewMount mount in added)
        {
            using OwnedFd target = OpenOrCreate(rootLease.Fd, mount.Path, directory: !mount.IsFile);
            Attach(new Entry(mount), mount.Path, target);
        }
        Seal(rootLease.Fd);
        return CopyToNamespace(rootLease.Fd);
    }

    private static void AddRuntimePath(
        SortedDictionary<string, Entry> entries, Dictionary<string, string> links, string path, BorrowedFd cgroupFd, int depth = 0)
    {
        if (entries.TryGetValue(path, out Entry? entry))
        {
            entry.Access |= RuntimeAccess(path, entry.Kind);
            return;
        }
        if (links.ContainsKey(path)) return;
        if (path is ProcPath or CgroupPath)
        {
            OwnedFd tree = path == ProcPath ? CreateProc() : CloneTree(cgroupFd, path, recursive: false);
            entries.Add(path, new Entry(tree, FileKind.Directory, LandlockAccessFs.ReadFile | LandlockAccessFs.ReadDir));
            return;
        }

        // O_PATH | O_NOFOLLOW pins a final alias such as /lib. Read that link, not a second lookup of its name.
        LinuxResult<OwnedFd> opened = OpenSource(path, OpenFlags.NoFollow);
        if (opened.Error == LinuxError.NoSuchFileOrDirectory) return;

        using OwnedFd source = opened.ThrowIfError($"open runtime path '{path}'");
        using FdLease lease = source.Borrow();
        LinuxFs.Statx(lease.Fd, [], StatxAtFlags.EmptyPath, StatxMask.Type, out var stat).ThrowIfError($"statx runtime path '{path}'");
        if ((stat.Mode & 0xF000) == 0xA000 /* S_IFLNK */)
        {
            if (depth >= 40) throw new LinuxException(LinuxError.TooManySymbolicLinks, $"resolve runtime path '{path}'");
            string target = ReadLink(lease.Fd, path);
            AddRuntimePath(entries, links, target, cgroupFd, depth + 1);
            if (entries.ContainsKey(target) || links.ContainsKey(target)) links.Add(path, target);
            return;
        }

        FileKind kind = (stat.Mode & 0xF000) switch
        {
            0x4000 /* S_IFDIR */ => FileKind.Directory,
            0x2000 /* S_IFCHR */ => FileKind.Device,
            _ => FileKind.File,
        };
        entries.Add(path, new Entry(CloneTree(lease.Fd, path, recursive: true), kind, RuntimeAccess(path, kind)));
    }

    private static string ReadLink(BorrowedFd fd, string path)
    {
        Span<byte> buffer = stackalloc byte[LinuxPath.MaxPathBytes];
        int length = LinuxFs.ReadLinkAt(fd, [], buffer).ThrowIfError($"read runtime link '{path}'");
        if (length == buffer.Length) throw new LinuxException(LinuxError.NameTooLong, $"read runtime link '{path}'");
        string target = Encoding.UTF8.GetString(buffer[..length]);
        return Normalize(Path.GetFullPath(target, path[..(path.LastIndexOf('/') + 1)]), runtime: true);
    }

    private static LandlockAccessFs RuntimeAccess(string path, FileKind kind)
    {
        LandlockAccessFs access = LandlockAccessFs.ReadFile;
        if (path == "/dev/null")
        {
            access |= LandlockAccessFs.WriteFile;
        }
        else
        {
            if (kind == FileKind.Directory) access |= LandlockAccessFs.ReadDir;
            if (!IsBeneath(path, ProcPath) && !IsBeneath(path, "/sys") && !IsBeneath(path, "/dev")) access |= LandlockAccessFs.Execute;
        }

        return access;
    }

    // No RESOLVE_UNIX even in a writable directory. Connections within a domain are exempt from
    // RESOLVE_UNIX; creating a socket file would still require MAKE_SOCK. The root of the view gets no rule either: a rule
    // for a directory covers everything beneath it, so it would add rights to every entry.
    // A component without network gets no port rule, so it could not use a port even in another network namespace. Only during
    // development, it can connect to the port on which System listens for Hot Reload in the empty network of the component. A service with
    // network can connect to everything, and opens only its ports. Port 0 of UDP is any free port: an answer needs one, and the
    // resolver of musl binds to it.
    private static OwnedFd CreateRuleset(NetworkRequest? network, ushort hotReloadPort)
    {
        const LandlockAccessNet bind = LandlockAccessNet.BindTcp | LandlockAccessNet.BindUdp;
        var attr = new LandlockRulesetAttr
        {
            HandledAccessFs = Landlock.GetSupportedAccessFs(ComponentSupervisor.RequiredLandlockAbi),
            HandledAccessNet = network is null ? Landlock.GetSupportedAccessNet(ComponentSupervisor.RequiredLandlockAbi) : bind,
            Scoped = Landlock.GetSupportedScope(ComponentSupervisor.RequiredLandlockAbi),
        };
        OwnedFd ruleset = Landlock.CreateRuleset(in attr, ComponentSupervisor.RequiredLandlockAbi).ThrowIfError("landlock_create_ruleset");
        try
        {
            using FdLease lease = ruleset.Borrow();
            if (network is null)
            {
                if (hotReloadPort != 0) Landlock.AddNetPortRule(lease.Fd, hotReloadPort, LandlockAccessNet.ConnectTcp).ThrowIfError("landlock_add_rule for Hot Reload");
                return ruleset;
            }
            Landlock.AddNetPortRule(lease.Fd, 0, LandlockAccessNet.BindUdp).ThrowIfError("landlock_add_rule for the free ports");
            foreach (int port in network.Listen)
            {
                // Port 0 would be every free port.
                if (port is < 1 or > ushort.MaxValue) throw new ArgumentException($"{port} is not a port.", nameof(network));
                Landlock.AddNetPortRule(lease.Fd, (ushort)port, bind).ThrowIfError($"landlock_add_rule for port {port}");
            }

            return ruleset;
        }
        catch
        {
            ruleset.Dispose();
            throw;
        }
    }

    /// <summary>Mounts everything in a root that is mounted nowhere itself, and adds the rules for it.</summary>
    private static OwnedFd CreateTree(SortedDictionary<string, Entry> entries, Dictionary<string, string> links, OwnedFd ruleset)
    {
        OwnedFd root = CreateRoot();
        try
        {
            using FdLease lease = root.Borrow();
            Fill(lease.Fd, entries, links, ruleset);
            return root;
        }
        catch
        {
            root.Dispose();
            throw;
        }
    }

    private static void Fill(BorrowedFd root, SortedDictionary<string, Entry> entries, Dictionary<string, string> links, OwnedFd ruleset)
    {
        using FdLease rulesetLease = ruleset.Borrow();

        foreach ((string path, Entry entry) in entries)
        {
            using (FdLease tree = entry.Tree.Borrow()) Landlock.AddPathBeneathRule(rulesetLease.Fd, tree.Fd, entry.Access).ThrowIfError($"landlock_add_rule '{path}'");

            // Only the tmpfs is ours to populate. A missing target below a mount is an error, even if
            // that mount is writable (e.g. a NoCrossMount grant with a covered directory on the host).
            bool directory = entry.Kind is FileKind.Directory or FileKind.DeviceDirectory;
            using OwnedFd target = HasMountedParent(path)
                ? OpenNested(root, path, directory ? OpenFlags.Directory : default)
                : OpenOrCreate(root, path, directory);
            Attach(entry, path, target);
        }

        foreach ((string path, string target) in links)
        {
            if (HasMountedParent(path))
            {
                // A link in a mounted directory must already be there and point to the path we granted.
                using var link = OpenNested(root, path, OpenFlags.NoFollow);
                using var lease = link.Borrow();
                if (ReadLink(lease.Fd, path) != target)
                    throw new IOException($"The runtime link '{path}' changed while preparing the component.");
                continue;
            }
            int separator = path.LastIndexOf('/');
            using OwnedFd parent = OpenOrCreate(root, path[..separator], directory: true);
            using FdLease parentLease = parent.Borrow();
            LinuxFs.SymlinkAt(Encoding.UTF8.GetBytes(target), parentLease.Fd, Encoding.UTF8.GetBytes(path[(separator + 1)..]))
                .ThrowIfError($"link '{path}' in the view");
        }

        Seal(root);

        bool HasMountedParent(string path)
        {
            for (int i = path.LastIndexOf('/'); i > 0; i = path.LastIndexOf('/', i - 1))
                if (entries.ContainsKey(path[..i])) return true;
            return false;
        }
    }

    /// <summary>Restricts the mount of an entry, and mounts it at a place in the view.</summary>
    private static void Attach(Entry entry, string path, OwnedFd target)
    {
        using FdLease tree = entry.Tree.Borrow();
        var attr = new MountAttr { AttrSet = entry.MountAttributes, Propagation = MountPropagation.Private };
        LinuxFs.MountSetAttr(tree.Fd, [], (uint)(OpenTreeFlags.EmptyPath | OpenTreeFlags.Recursive), in attr).ThrowIfError($"restrict the mount of '{path}'");
        using FdLease targetLease = target.Borrow();
        LinuxFs.MoveMount(tree.Fd, [], targetLease.Fd, [], MoveMountFlags.FromEmptyPath | MoveMountFlags.ToEmptyPath).ThrowIfError($"mount '{path}' in the view");
    }

    private static void Seal(BorrowedFd root)
    {
        var seal = new MountAttr { AttrSet = MountAttrFlags.ReadOnly, Propagation = MountPropagation.Private };
        LinuxFs.MountSetAttr(root, [], (uint)OpenTreeFlags.EmptyPath, in seal).ThrowIfError("seal the root of the view");
    }

    private static OwnedFd CopyToNamespace(BorrowedFd root)
    {
        LinuxResult<OwnedFd> mountNamespace = LinuxFs.OpenTree(root, [], OpenTreeFlags.EmptyPath | OpenTreeFlags.Recursive | OpenTreeFlags.CloExec | OpenTreeFlags.Namespace);
        if (mountNamespace.Error == LinuxError.InvalidArgument) throw new PlatformNotSupportedException("Confined components require OPEN_TREE_NAMESPACE (Linux 7.0 or later).");
        return mountNamespace.ThrowIfError("create the mount namespace of the view");
    }

    // Only holds mountpoints and links, and is read-only once it does.
    private static OwnedFd CreateRoot() =>
        CreateFileSystem("tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev | MountAttrFlags.NoExec, ("mode", "0755"));

    // An instance of its own: without the global files, such as /proc/sys and /proc/kallsyms, and with only the processes
    // that the component may trace, which its Landlock domain limits to its own.
    private static OwnedFd CreateProc() =>
        CreateFileSystem("proc", MountAttrFlags.None, ("subset", "pid"), ("hidepid", "ptraceable"));

    /// <summary>Creates a filesystem that is mounted nowhere yet.</summary>
    internal static OwnedFd CreateFileSystem(string type, MountAttrFlags attributes, params ReadOnlySpan<(string Name, string Value)> options)
    {
        using OwnedFd context = LinuxFs.FsOpen(Encoding.UTF8.GetBytes(type)).ThrowIfError("fsopen");
        using FdLease lease = context.Borrow();
        foreach ((string name, string value) in options)
            LinuxFs.FsConfig(lease.Fd, FsConfigCommand.SetString, Encoding.UTF8.GetBytes(name), Encoding.UTF8.GetBytes(value)).ThrowIfError($"fsconfig {name}");
        LinuxFs.FsConfig(lease.Fd, FsConfigCommand.CmdCreate, []).ThrowIfError("create filesystem");
        return LinuxFs.FsMount(lease.Fd, FsMountFlags.CloExec, attributes).ThrowIfError("fsmount");
    }

    /// <summary>Clones the mount of a directory or a file that is already open. The clone is mounted nowhere yet.</summary>
    internal static OwnedFd CloneTree(BorrowedFd source, string path, bool recursive) =>
        LinuxFs.OpenTree(source, [], OpenTreeFlags.EmptyPath | OpenTreeFlags.Clone | OpenTreeFlags.CloExec |
            (recursive ? OpenTreeFlags.Recursive : OpenTreeFlags.None)).ThrowIfError($"clone the mount of '{path}'");

    private static LinuxResult<OwnedFd> OpenSource(string path, OpenFlags flags)
    {
        var how = OpenHow.Create(OpenFlags.Path | OpenFlags.CloExec | flags, resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        return LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
    }

    // Never follow a link, whose absolute target would be a path of the supervisor.
    private static OwnedFd OpenNested(BorrowedFd root, string path, OpenFlags flags)
    {
        var how = OpenHow.Create(OpenFlags.Path | OpenFlags.CloExec | flags, resolve: ResolveFlags.Beneath | ResolveFlags.NoSymlinks);
        return LinuxFs.OpenAt2(root, Encoding.UTF8.GetBytes(path[1..]), in how).ThrowIfError($"open nested mountpoint of '{path}'");
    }

    private static OwnedFd OpenOrCreate(BorrowedFd root, string path, bool directory)
    {
        OwnedFd current = OpenTarget(root, "."u8, directory: true).ThrowIfError("open the root of the view");
        string[] names = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < names.Length; i++)
        {
            using OwnedFd parent = current;
            using FdLease lease = parent.Borrow();
            byte[] name = Encoding.UTF8.GetBytes(names[i]);
            bool isDirectory = directory || i < names.Length - 1;
            LinuxResult<OwnedFd> next = OpenTarget(lease.Fd, name, isDirectory);
            if (next.Error == LinuxError.NoSuchFileOrDirectory)
            {
                if (isDirectory)
                {
                    LinuxFs.MkdirAt(lease.Fd, name).ThrowIfError($"create the mountpoint of '{path}'");
                    // The supervisor's umask must not prevent the component from reaching its grants.
                    LinuxFs.FchmodAt(lease.Fd, name, 0x1ED /* 0755 */).ThrowIfError($"set mountpoint mode for '{path}'");
                }
                else
                {
                    var create = OpenHow.Create(OpenFlags.Create | OpenFlags.Exclusive | OpenFlags.CloExec, mode: 0x124 /* 0444 */);
                    LinuxFs.OpenAt2(lease.Fd, name, in create).ThrowIfError($"create the mountpoint of '{path}'").Dispose();
                }
                next = OpenTarget(lease.Fd, name, isDirectory);
            }
            current = next.ThrowIfError($"open the mountpoint of '{path}'");
        }
        return current;

        static LinuxResult<OwnedFd> OpenTarget(BorrowedFd parent, ReadOnlySpan<byte> name, bool directory)
        {
            var how = OpenHow.Create(OpenFlags.Path | OpenFlags.CloExec | (directory ? OpenFlags.Directory : default),
                resolve: ResolveFlags.Beneath | ResolveFlags.NoSymlinks | ResolveFlags.NoCrossMount);
            return LinuxFs.OpenAt2(parent, name, in how);
        }
    }

    private static string Normalize(string path, bool runtime = false)
    {
        if (!path.StartsWith('/')) throw new ArgumentException($"The path '{path}' of a component must be absolute.", nameof(path));
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // Procfs and the cgroup tree come from private sources, never from their host paths.
        if (runtime && path is ProcPath or CgroupPath) return path;
        // The second view of the image has the same inodes as the root, and Landlock rules follow inodes.
        if (path == "/" || IsBeneath(path, RootFileSystem.ImagePath) || IsBeneath(RootFileSystem.ImagePath, path) ||
            IsBeneath(path, ProcPath) || IsBeneath(path, CgroupPath) || IsBeneath(CgroupPath, path))
            throw new ArgumentException($"A component cannot be granted '{path}'.", nameof(path));
        return path;
    }

    internal static bool IsBeneath(string path, string directory) =>
        path.StartsWith(directory, StringComparison.Ordinal) && (path.Length == directory.Length || path[directory.Length] == '/');

    private enum FileKind
    {
        File,
        Directory,
        Device,
        DeviceDirectory,
    }

    private sealed class Entry(OwnedFd tree, FileKind kind, LandlockAccessFs access)
    {
        public Entry(ViewMount mount) : this(mount.Tree, mount.IsFile ? FileKind.File : mount.HasDevices ? FileKind.DeviceDirectory : FileKind.Directory, mount.Access)
        {
        }

        public OwnedFd Tree { get; } = tree;

        public FileKind Kind { get; } = kind;

        public LandlockAccessFs Access { get; set; } = access;

        // What the mounts enforce by themselves. A device stays writable on a read-only mount, which only protects its inode.
        public MountAttrFlags MountAttributes =>
            MountAttrFlags.NoSuid |
            (Kind is FileKind.Device or FileKind.DeviceDirectory ? MountAttrFlags.ReadOnly : MountAttrFlags.NoDev) |
            ((Access & ~ReadAccess) == 0 ? MountAttrFlags.ReadOnly : MountAttrFlags.None) |
            ((Access & LandlockAccessFs.Execute) == 0 ? MountAttrFlags.NoExec : MountAttrFlags.None);
    }
}
