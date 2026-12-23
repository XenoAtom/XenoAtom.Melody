// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Capabilities;

namespace XenoAtom.Melody.Runtime;

/// <summary>A debugger that somebody has sent for a service.</summary>
/// <param name="Folder">The folder with its files on the machine. Everybody can read and execute them, and nobody but System can write them.</param>
/// <param name="Program">The path of its program in this folder.</param>
/// <param name="Arguments">The arguments of the program.</param>
internal sealed record DebuggerLaunch(string Folder, string Program, string[] Arguments);

/// <summary>What a debugger shares with the service that it looks into.</summary>
/// <param name="Service">The id of the service.</param>
/// <param name="UserId">The user of the service.</param>
/// <param name="Tree">The mounts of the service, from <see cref="ComponentFileView.TakeTree"/>.</param>
internal sealed record DebuggedProcess(string Service, uint UserId, OwnedFd Tree) : IDisposable
{
    /// <inheritdoc />
    public void Dispose() => Tree.Dispose();
}

// A debugger beside a service. As everything of development, it needs a service that was started with ServiceLaunchSpec.Development.
public sealed partial class ComponentSupervisor
{
    /// <summary>Where a debugger finds its own files. The service does not see them.</summary>
    internal const string DebuggerDirectory = "/melody/debugger";

    /// <summary>The home of a debugger, which is empty at its start. The service does not see it: what a debugger loads from there must not come from the service.</summary>
    internal const string DebuggerHome = "/melody/debugger-home";

    /// <summary>The limits of a debugger. It has a group of its own, so that a large one does not end the service by its memory.</summary>
    internal static readonly ResourceQuota DebuggerQuota = new(MemoryBytes: 512L * 1024 * 1024, CpuQuotaPercent: 200, MaxPids: 256, MaxOpenFiles: 4096);

    /// <summary>
    /// Starts a debugger beside a service. It has the user of the service and sees the same files, with the pipes that .NET has created for it, and in <c>/proc</c> only the processes of the service
    /// and itself. It has no capability, and an empty network. Neither Landlock nor seccomp restricts it: a process with a Landlock domain cannot look into one that has another domain.
    /// </summary>
    /// <param name="service">The service.</param>
    /// <param name="launch">The debugger.</param>
    /// <returns>The debugger, which has just started.</returns>
    /// <exception cref="ArgumentException">An argument has a NUL.</exception>
    /// <exception cref="InvalidOperationException">The service was not started for development.</exception>
    /// <exception cref="ObjectDisposedException">The service has ended.</exception>
    /// <exception cref="TimeoutException">The processes of an earlier debugger of this service cannot be ended.</exception>
    /// <exception cref="LinuxException">The kernel refused a step, or the program is not one that this machine can start.</exception>
    /// <exception cref="IOException">The cgroup cannot be set up.</exception>
    internal DebuggerProcess StartDebugger(SandboxAccess service, DebuggerLaunch launch)
    {
        DebuggedProcess debugged = service.Debugged ?? throw new InvalidOperationException("The service was not started for development.");
        string group = $"debugger/{debugged.Service}", cgroupPath = _cgroupManager.GetCgroupPath(group);
        string user = debugged.UserId.ToString(CultureInfo.InvariantCulture), program = $"{DebuggerDirectory}/{launch.Program}";
        var added = new List<ViewMount>();
        OwnedFd? cgroupFd = null, mountNamespace = null, connection = null, input = null, errors = null;
        SpawnResult? child = null;
        try
        {
            using (OwnedFd folder = OpenWithoutLinks(launch.Folder, OpenFlags.Path | OpenFlags.Directory).ThrowIfError($"open '{launch.Folder}'"))
            using (FdLease lease = folder.Borrow())
            {
                added.Add(new ViewMount(DebuggerDirectory, ComponentFileView.CloneTree(lease.Fd, launch.Folder, recursive: false), MapDirectoryRightsToLandlock(DirectoryRights.Read | DirectoryRights.List | DirectoryRights.Execute)));
            }
            added.Add(new ViewMount(DebuggerHome, ComponentFileView.CreateFileSystem("tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev | MountAttrFlags.NoExec, ("mode", "0700"), ("uid", user), ("gid", user), ("size", "67108864")),
                MapDirectoryRightsToLandlock(DirectoryRights.ReadWrite)));
            using (FdLease tree = debugged.Tree.Borrow()) mountNamespace = ComponentFileView.CreateNamespace(tree.Fd, added);

            _cgroupManager.KillCgroup(cgroupPath, s_previousInstanceTimeout);
            _cgroupManager.CreateAndConfigureCgroup(group, DebuggerQuota, out cgroupFd);
            (connection, input) = UnixSocket.SocketPair(SocketType.Stream | SocketType.CloExec).ThrowIfError("create the connection of the debugger");
            errors = MemFd.Create("debugger-errors"u8).ThrowIfError("create the file for the errors of the debugger");

            using FdPin cgroup = cgroupFd!.Pin();
            using FdPin files = mountNamespace.Pin();
            using FdPin standard = input.Pin();
            using FdPin error = errors.Pin();
            child = SpawnOrThrow(new SpawnOptions
            {
                ExecutablePath = program,
                Arguments = [program, .. launch.Arguments],
                Environment =
                [
                    $"DOTNET_ROOT={DotnetRoot}",
                    "DOTNET_EnableDiagnostics=0", // For the debugger itself, when it is a program of .NET.
                    $"HOME={DebuggerHome}",
                    $"TMPDIR={DiagnosticsDirectory}/{debugged.Service}", // There are the pipes to the runtime of the service.
                ],
                WorkingDirectory = DebuggerDirectory,
                Flags = SpawnFlags.CloseOtherFds | SpawnFlags.ResetSignals | SpawnFlags.DropCapabilities | SpawnFlags.SetUidGid | SpawnFlags.DropSupplementaryGroups,
                CloneFlags = SupervisedCloneFlags | CloneFlags.IntoCgroup | CloneFlags.NewIpc | CloneFlags.NewUts | CloneFlags.NewNet,
                CgroupFd = cgroup.Fd,
                MountNamespaceFd = files.Fd,
                Uid = debugged.UserId,
                Gid = debugged.UserId,
                FdMappings = [new(standard.Fd, 0), new(standard.Fd, 1), new(error.Fd, 2)],
                RLimits = [new(RLimitResource.NoFile, (ulong)DebuggerQuota.MaxOpenFiles, (ulong)DebuggerQuota.MaxOpenFiles), new(RLimitResource.Core, 0, 0)],
            });
            return new DebuggerProcess(new SupervisedProcess(debugged.Service, string.Empty, child.Pid, child.PidFd, cgroupPath, _cgroupManager), connection, input, errors);
        }
        catch
        {
            child?.Dispose();
            connection?.Dispose();
            input?.Dispose();
            errors?.Dispose();
            if (cgroupFd is not null) _cgroupManager.RemoveAfterFailedLaunch(cgroupPath);
            throw;
        }
        finally
        {
            foreach (ViewMount mount in added) mount.Tree.Dispose();
            mountNamespace?.Dispose();
            cgroupFd?.Dispose();
        }
    }
}

/// <summary>A debugger that System has started beside a service. The kernel ends it when this object is disposed, and when System ends.</summary>
internal sealed class DebuggerProcess : IDisposable
{
    private const int MaxErrorLength = 4096;

    private readonly SupervisedProcess _process;
    private readonly OwnedFd _errors;
    private OwnedFd? _connection;

    /// <summary>Creates the object, which owns everything.</summary>
    /// <param name="process">The process.</param>
    /// <param name="connection">The end of its standard input and output for the editor.</param>
    /// <param name="input">A copy of the other end.</param>
    /// <param name="errors">The file with its standard error output.</param>
    internal DebuggerProcess(SupervisedProcess process, OwnedFd connection, OwnedFd input, OwnedFd errors)
    {
        _process = process;
        _connection = connection;
        Input = input;
        _errors = errors;
    }

    /// <summary>Gets the process, to wait for its end.</summary>
    internal SupervisedProcess Process => _process;

    /// <summary>
    /// Gets the end that is the standard input of the debugger. It tells when the editor has closed its end, also when the debugger does not read. As long as it is open, the editor does not see the end
    /// of the debugger, so dispose this object soon after it.
    /// </summary>
    internal OwnedFd Input { get; }

    /// <summary>Gives the connection to the caller.</summary>
    /// <exception cref="InvalidOperationException">Somebody has it already.</exception>
    internal OwnedFd TakeConnection() => Interlocked.Exchange(ref _connection, null) ?? throw new InvalidOperationException("The connection of the debugger was taken already.");

    /// <summary>Reads the beginning of what the debugger has written to its standard error output.</summary>
    /// <exception cref="LinuxException">It cannot be read.</exception>
    internal string ReadErrors()
    {
        Span<byte> buffer = stackalloc byte[MaxErrorLength];
        using FdLease lease = _errors.Borrow();
        int length = 0;
        while (length < buffer.Length)
        {
            int count = LinuxIO.PRead(lease.Fd, buffer[length..], length).ThrowIfError("read the errors of the debugger");
            if (count == 0) break;
            length += count;
        }
        return Encoding.UTF8.GetString(buffer[..length]);
    }

    /// <summary>Kills the debugger and all that it has started, and removes their group. It waits until they are gone.</summary>
    /// <param name="timeout">How long to wait.</param>
    /// <exception cref="TimeoutException">Processes are left after this time.</exception>
    /// <exception cref="IOException">The group cannot be used.</exception>
    /// <exception cref="UnauthorizedAccessException">The group cannot be changed.</exception>
    internal void KillAndRemoveGroup(TimeSpan timeout) => _process.KillAndRemoveGroup(timeout);

    /// <inheritdoc />
    public void Dispose()
    {
        _process.Dispose();
        Interlocked.Exchange(ref _connection, null)?.Dispose();
        Input.Dispose();
        _errors.Dispose();
    }
}
