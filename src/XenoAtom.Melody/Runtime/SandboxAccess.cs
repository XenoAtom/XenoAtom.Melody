// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// The way for System into the sandbox of a service with <see cref="ServiceLaunchSpec.Development"/>. It holds descriptors and no paths, because the service can put a link at any path that it writes.
/// </summary>
internal sealed class SandboxAccess : IDisposable
{
    /// <summary>How many connections one call takes. Whoever reaches the port can open as many as it likes.</summary>
    private const int MaxConnections = 16;

    /// <summary>How many names one call reads. The service writes them too.</summary>
    private const int MaxNames = 1000;

    private readonly OwnedFd _diagnostics;
    private readonly uint? _expectedUser;

    /// <summary>Creates the object, which owns the descriptors.</summary>
    /// <param name="diagnostics">The folder in which .NET creates its socket.</param>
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

    /// <summary>Gets the socket that listens for the agent of Hot Reload, to wait for a connection, or <see langword="null"/>. It belongs to this object.</summary>
    internal OwnedFd? HotReload { get; }

    /// <summary>Gets the port on <c>127.0.0.1</c> to which the agent connects, or 0 without Hot Reload.</summary>
    internal ushort HotReloadPort { get; }

    /// <summary>Takes the connection of the agent, and never waits. All others are closed: those of somebody else, those that have ended already, and what comes after the one of the agent.</summary>
    /// <returns>The connection, or <see cref="LinuxError.TryAgain"/> when it does not wait.</returns>
    /// <exception cref="InvalidOperationException">The service runs without Hot Reload.</exception>
    /// <exception cref="ObjectDisposedException">This object was disposed, or <see cref="EndHotReload"/> was called.</exception>
    internal LinuxResult<OwnedFd> AcceptHotReload()
    {
        using FdLease lease = (HotReload ?? throw new InvalidOperationException("The service runs without Hot Reload.")).Borrow();
        var connections = new List<OwnedFd>();
        OwnedFd? agent = null;
        try
        {
            for (int i = 0; i < MaxConnections; i++)
            {
                LinuxResult<OwnedFd> accepted = UnixSocket.Accept4(lease.Fd, SocketType.CloExec | SocketType.NonBlocking);
                if (accepted.IsSuccess) connections.Add(accepted.Value);
                else if (accepted.Error == LinuxError.TryAgain) break;
                else if (accepted.Error != LinuxError.ConnectionAborted && accepted.Error != LinuxError.Interrupted) return accepted; // Otherwise, the other side has gone before this call.
            }
            if (connections.Count == 0) return LinuxError.TryAgain;

            // Once for all of them, because the list can be long: each socket of the machine is in it.
            HashSet<ushort>? ports = _expectedUser is { } user ? ListPorts(user) : null;
            agent = connections.Find(connection =>
            {
                using FdLease connectionLease = connection.Borrow();
                return !UnixSocket.HasPeerClosed(connectionLease.Fd) && (ports is null || (LoopbackSocket.GetPeerPort(connectionLease.Fd) is { IsSuccess: true } port && ports.Contains(port.Value)));
            });
            return agent is null ? LinuxError.TryAgain : LinuxResult<OwnedFd>.Success(agent);
        }
        finally
        {
            foreach (OwnedFd connection in connections)
            {
                if (connection != agent) connection.Dispose();
            }
        }
    }

    /// <summary>Closes the port for Hot Reload, with all connections that wait. The one that was taken stays.</summary>
    internal void EndHotReload() => HotReload?.Dispose();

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
    }

    private static string GetPath(int descriptor) => string.Create(CultureInfo.InvariantCulture, $"/proc/self/fd/{descriptor}");

    /// <summary>Lists the ports of <c>127.0.0.1</c> from which a user is connected with the port for Hot Reload on the network of the machine. TCP itself does not tell who the other side is, only the list of all sockets.</summary>
    private HashSet<ushort> ListPorts(uint user)
    {
        var ports = new HashSet<ushort>();

        // sl local_address rem_address st tx_queue:rx_queue tr:tm->when retrnsmt uid …. The agent can use an IPv6 socket for an IPv4 address.
        foreach ((string path, string address) in new[] { ("/proc/net/tcp", "0100007F:"), ("/proc/net/tcp6", "0000000000000000FFFF00000100007F:") })
        {
            string remote = string.Create(CultureInfo.InvariantCulture, $" {address}{HotReloadPort:X4} ");
            foreach (string line in File.ReadLines(path))
            {
                if (!line.Contains(remote, StringComparison.Ordinal)) continue;
                string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length > 7 && fields[1].StartsWith(address, StringComparison.Ordinal) && uint.TryParse(fields[7], NumberStyles.None, CultureInfo.InvariantCulture, out uint owner) && owner == user)
                {
                    ports.Add(ushort.Parse(fields[1].AsSpan(address.Length), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                }
            }
        }
        return ports;
    }
}
