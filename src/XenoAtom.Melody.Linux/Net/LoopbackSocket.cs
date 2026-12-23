using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// TCP sockets on <c>127.0.0.1</c>. They belong to the network namespace of the thread that creates them, wherever they are used later.
/// </summary>
/// <remarks><see cref="UnixSocket.Accept4"/> takes the connections, and <see cref="UnixSocket.HasPeerClosed"/> tells which of them have ended.</remarks>
public static unsafe class LoopbackSocket
{
    /// <summary><c>127.0.0.1</c> in the byte order of the network. Everything in <c>127.0.0.0/8</c> is on the loopback device, so another address can have the same port.</summary>
    private static readonly uint s_address = BinaryPrimitives.ReverseEndianness(0x7F00_0001u);

    // struct sockaddr_in. The port and the address have the byte order of the network, and both architectures have the other one.
    [StructLayout(LayoutKind.Sequential)]
    private struct SockAddrIn
    {
        public ushort Family;
        public ushort Port;
        public uint Address;
        public ulong Zero;
    }

    /// <summary>Creates a socket that listens. It does not block.</summary>
    /// <param name="port">The port, or 0 for any free one, which <see cref="GetPort"/> then tells.</param>
    /// <param name="backlog">How many connections can wait.</param>
    /// <returns>The socket, or <see cref="LinuxError.AddressInUse"/> when somebody else has the port.</returns>
    public static LinuxResult<OwnedFd> Listen(ushort port = 0, int backlog = 8)
    {
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Socket, (int)SocketDomain.InterNetwork, (int)(SocketType.Stream | SocketType.CloExec | SocketType.NonBlocking), 0);
        if (LinuxError.TryGetError(raw, out LinuxError error)) return error;

        var socket = new OwnedFd((int)raw);
        using (FdLease lease = socket.Borrow())
        {
            var address = new SockAddrIn { Family = (ushort)SocketDomain.InterNetwork, Port = BinaryPrimitives.ReverseEndianness(port), Address = s_address };
            LinuxResult result = LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.Bind, lease.RawFd, (nint)(&address), sizeof(SockAddrIn)));
            if (result.IsSuccess) result = UnixSocket.Listen(lease.Fd, backlog);
            if (result.IsSuccess) return LinuxResult<OwnedFd>.Success(socket);
            error = result.Error;
        }
        socket.Dispose();
        return error;
    }

    /// <summary>Gets the port of a socket itself.</summary>
    /// <param name="socketFd">An IPv4 socket.</param>
    /// <returns>The port, <see cref="LinuxError.AddressNotAvailable"/> when its address is not <c>127.0.0.1</c>, or <see cref="LinuxError.InvalidArgument"/> for a socket of another family.</returns>
    public static LinuxResult<ushort> GetPort(BorrowedFd socketFd) => ReadPort(LinuxSyscallId.GetSockName, socketFd);

    /// <summary>Gets the port of the other side of a connection.</summary>
    /// <param name="socketFd">An IPv4 socket that is connected.</param>
    /// <returns>The port, <see cref="LinuxError.NotConnected"/>, <see cref="LinuxError.AddressNotAvailable"/> when the address of the other side is not <c>127.0.0.1</c>, or <see cref="LinuxError.InvalidArgument"/>
    /// for a socket of another family.</returns>
    public static LinuxResult<ushort> GetPeerPort(BorrowedFd socketFd) => ReadPort(LinuxSyscallId.GetPeerName, socketFd);

    private static LinuxResult<ushort> ReadPort(LinuxSyscallId call, BorrowedFd socketFd)
    {
        SockAddrIn address = default;
        uint length = (uint)sizeof(SockAddrIn);
        nint raw = LinuxSyscall.Syscall3(call, socketFd.RawFd, (nint)(&address), (nint)(&length));
        if (LinuxError.TryGetError(raw, out LinuxError error)) return error;
        if (address.Family != (ushort)SocketDomain.InterNetwork) return LinuxError.InvalidArgument;
        return address.Address == s_address ? LinuxResult<ushort>.Success(BinaryPrimitives.ReverseEndianness(address.Port)) : LinuxError.AddressNotAvailable;
    }
}
