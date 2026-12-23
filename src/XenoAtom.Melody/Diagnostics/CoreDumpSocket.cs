// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// The socket to which the kernel sends the memory of each process that crashes, while <c>kernel.core_pattern</c> names it. System creates it, and keeps it when the service that receives the dumps
/// ends: a crash then waits for the next instance of the service.
/// </summary>
internal static class CoreDumpSocket
{
    /// <summary>The directory of the socket, which only root can enter.</summary>
    internal const string Directory = "/run/melody-crash";

    /// <summary>The path of the socket.</summary>
    internal const string SocketPath = Directory + "/coredump.sock";

    // Crashes that wait for their turn. The kernel ends a process without a dump when the queue is full.
    private const int Backlog = 16;

    private static readonly Lock s_lock = new();
    private static OwnedFd? s_listener;

    /// <summary>Gives a copy of the listening socket, which belongs to the caller. The first call creates the socket, in place of the one of a process that has ended.</summary>
    /// <exception cref="LinuxException">The socket cannot be created or copied.</exception>
    /// <exception cref="IOException">The directory cannot be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The directory belongs to somebody else.</exception>
    internal static OwnedFd Open()
    {
        lock (s_lock)
        {
            s_listener ??= Listen();
            using FdLease lease = s_listener.Borrow();
            return new OwnedFd((int)LinuxIO.Fcntl(lease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError("copy the coredump socket"));
        }
    }

    /// <summary>
    /// Has the kernel send all dumps to the socket from now on. A crashed process then ends only when somebody has accepted its connection, so this is for the time while a service does.
    /// At all other times, <see cref="CoreDumpFiles.Use"/> is right.
    /// </summary>
    /// <exception cref="IOException">The kernel has refused it.</exception>
    /// <exception cref="UnauthorizedAccessException">The caller is not root.</exception>
    internal static void Use() => File.WriteAllText(CoreDumpFiles.PatternPath, "@@" + SocketPath);

    /// <summary>Closes the connections that wait in the socket. Their processes end without a dump.</summary>
    /// <returns>How many there were.</returns>
    /// <exception cref="LinuxException">The kernel does not accept them.</exception>
    internal static int CloseWaiting()
    {
        lock (s_lock)
        {
            if (s_listener is null) return 0;
            using FdLease lease = s_listener.Borrow();
            for (int count = 0; ; count++)
            {
                LinuxResult<OwnedFd> accepted = UnixSocket.Accept4(lease.Fd, SocketType.CloExec);
                if (accepted.IsError && accepted.Error == LinuxError.TryAgain) return count;
                accepted.ThrowIfError("accept a crash").Dispose();
            }
        }
    }

    private static OwnedFd Listen()
    {
        PrivateDirectory.CreateOrRestrict(Directory);
        byte[] path = Encoding.UTF8.GetBytes(SocketPath);
        LinuxResult removed = LinuxFs.UnlinkAt(BorrowedFd.AtFdCwd, path);
        if (removed.IsError && removed.Error != LinuxError.NoSuchFileOrDirectory) removed.ThrowIfError("remove the previous coredump socket");

        OwnedFd listener = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec | SocketType.NonBlocking).ThrowIfError("create the coredump socket");
        try
        {
            using FdLease lease = listener.Borrow();
            UnixSocket.Bind(lease.Fd, path).ThrowIfError("bind the coredump socket");
            UnixSocket.Listen(lease.Fd, Backlog).ThrowIfError("listen on the coredump socket");
            return listener;
        }
        catch
        {
            listener.Dispose();
            throw;
        }
    }
}
