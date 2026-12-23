// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// The socket to which the kernel sends the memory of each process that crashes, while <c>kernel.core_pattern</c> names it. System creates it, and keeps it when the service that receives the dumps
/// ends: a crash then waits for the next instance of the service.
/// </summary>
internal static class CoreDumpSocket
{
    /// <summary>The path of the socket. Only root can enter its directory.</summary>
    internal const string SocketPath = CrashReporter.VolatileDirectory + "/coredump.sock";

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

    private static OwnedFd Listen()
    {
        CrashReportStore.CreatePrivateDirectory(CrashReporter.VolatileDirectory);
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
