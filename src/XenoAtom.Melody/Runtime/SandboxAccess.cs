// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.Net;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// The way for System into the sandbox of a service with <see cref="ServiceLaunchSpec.Development"/>. It holds descriptors and no paths, because the service can put a link at any path that it writes.
/// </summary>
internal sealed class SandboxAccess : IDisposable
{
    /// <summary>How many connections one call can refuse. The service itself can open as many as it likes.</summary>
    private const int MaxRefused = 16;

    /// <summary>How many names one call reads. The service writes them too.</summary>
    private const int MaxNames = 1000;

    private readonly OwnedFd _diagnostics;
    private readonly uint? _expectedUser;

    /// <summary>Creates the object, which owns the descriptors.</summary>
    /// <param name="diagnostics">The folder in which .NET creates its socket and its pipes.</param>
    /// <param name="hotReload">The socket that listens for the agent of Hot Reload, or <see langword="null"/>.</param>
    /// <param name="expectedUser">The user of the service when others can reach the port too, because it is one of the machine.</param>
    internal SandboxAccess(OwnedFd diagnostics, OwnedFd? hotReload, uint? expectedUser)
    {
        _diagnostics = diagnostics;
        HotReload = hotReload;
        _expectedUser = expectedUser;
        if (hotReload is null) return;
        using FdLease lease = hotReload.Borrow();
        HotReloadPort = LoopbackSocket.GetPort(lease.Fd).ThrowIfError("read the port for Hot Reload");
    }

    /// <summary>Gets or sets what a debugger needs, or <see langword="null"/> before the start of the service. It belongs to this object.</summary>
    internal DebuggedProcess? Debugged { get; set; }

    /// <summary>Gets the socket that listens for the agent of Hot Reload, to wait for a connection, or <see langword="null"/>. It belongs to this object.</summary>
    internal OwnedFd? HotReload { get; }

    /// <summary>Gets the port on <c>127.0.0.1</c> to which the agent connects, or 0 without Hot Reload.</summary>
    internal ushort HotReloadPort { get; }

    /// <summary>Takes the next connection of the agent, and never waits. Connections of others and those that have ended already are closed.</summary>
    /// <returns>The connection, or <see cref="LinuxError.TryAgain"/> when none waits.</returns>
    /// <exception cref="InvalidOperationException">The service runs without Hot Reload.</exception>
    /// <exception cref="ObjectDisposedException">This object was disposed.</exception>
    internal LinuxResult<OwnedFd> AcceptHotReload()
    {
        using FdLease lease = (HotReload ?? throw new InvalidOperationException("The service runs without Hot Reload.")).Borrow();
        for (int i = 0; i < MaxRefused; i++)
        {
            LinuxResult<OwnedFd> accepted = UnixSocket.Accept4(lease.Fd, SocketType.CloExec | SocketType.NonBlocking);
            if (accepted.IsError)
            {
                // The other side has gone before this call.
                if (accepted.Error == LinuxError.ConnectionAborted || accepted.Error == LinuxError.Interrupted) continue;
                return accepted;
            }

            using (FdLease connection = accepted.Value.Borrow())
            {
                if (!UnixSocket.HasPeerClosed(connection.Fd) && (_expectedUser is not { } user || IsOf(user, connection.Fd))) return accepted;
            }
            accepted.Value.Dispose();
        }
        return LinuxError.TryAgain;
    }

    /// <summary>Connects to the socket on which .NET listens for profilers.</summary>
    /// <param name="processId">The process, because one that the service has started can have such a socket too.</param>
    /// <returns>The connection. It does not block.</returns>
    /// <exception cref="LinuxException">There is no such socket, or it takes no connection.</exception>
    /// <exception cref="ObjectDisposedException">This object was disposed.</exception>
    internal OwnedFd ConnectDiagnostics(int processId)
    {
        const string operation = "connect to the diagnostics of the service";
        using FdLease folder = _diagnostics.Borrow();
        string prefix = string.Create(CultureInfo.InvariantCulture, $"dotnet-diagnostic-{processId}-");
        string? name = Directory.EnumerateFileSystemEntries(GetPath(folder.RawFd)).Take(MaxNames).Select(static path => Path.GetFileName(path))
            .FirstOrDefault(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith("-socket", StringComparison.Ordinal));
        if (name is null) throw new LinuxException(LinuxError.NoSuchFileOrDirectory, operation);

        // Never what a link names: System would connect to a socket of its own.
        var how = OpenHow.Create(OpenFlags.Path | OpenFlags.CloExec, resolve: ResolveFlags.Beneath | ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks | ResolveFlags.NoCrossMount);
        using OwnedFd entry = LinuxFs.OpenAt2(folder.Fd, Encoding.UTF8.GetBytes(name), in how).ThrowIfError(operation);
        using FdLease entryLease = entry.Borrow();
        OwnedFd socket = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec | SocketType.NonBlocking).ThrowIfError(operation);
        try
        {
            using FdLease lease = socket.Borrow();
            UnixSocket.Connect(lease.Fd, Encoding.UTF8.GetBytes(GetPath(entryLease.RawFd))).ThrowIfError(operation);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _diagnostics.Dispose();
        HotReload?.Dispose();
        Debugged?.Dispose();
    }

    private static string GetPath(int descriptor) => string.Create(CultureInfo.InvariantCulture, $"/proc/self/fd/{descriptor}");

    /// <summary>Gets whether the other end of a connection on the loopback device of the machine is a socket of a user. TCP itself does not tell it, only the list of all sockets.</summary>
    private bool IsOf(uint user, BorrowedFd connection)
    {
        LinuxResult<ushort> port = LoopbackSocket.GetPeerPort(connection);
        if (port.IsError) return false;
        string addresses = string.Create(CultureInfo.InvariantCulture, $"0100007F:{port.Value:X4} 0100007F:{HotReloadPort:X4}");

        // sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid …. The agent can use an IPv6 socket for an IPv4 address.
        foreach ((string path, string text) in new[] { ("/proc/net/tcp", addresses), ("/proc/net/tcp6", addresses.Replace("0100007F", "0000000000000000FFFF00000100007F")) })
        {
            foreach (string line in File.ReadLines(path))
            {
                if (!line.Contains(text, StringComparison.Ordinal)) continue;
                string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return fields.Length > 7 && uint.TryParse(fields[7], NumberStyles.None, CultureInfo.InvariantCulture, out uint owner) && owner == user;
            }
        }
        return false;
    }
}
