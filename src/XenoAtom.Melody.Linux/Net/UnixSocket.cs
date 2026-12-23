using System.Buffers.Binary;
using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// Linux socket address families (<c>AF_*</c>).
/// </summary>
public enum SocketDomain : int
{
    /// <summary>UNIX domain local IPC sockets (<c>AF_UNIX</c> / <c>AF_LOCAL</c>).</summary>
    Unix = 1,
    /// <summary>IPv4 (<c>AF_INET</c>).</summary>
    InterNetwork = 2,
    /// <summary>Linux kernel Netlink sockets (<c>AF_NETLINK</c>).</summary>
    Netlink = 16,
}

/// <summary>
/// Linux socket types (<c>SOCK_*</c>), combinable with <see cref="SocketType.NonBlocking"/> and <see cref="SocketType.CloExec"/>.
/// </summary>
[Flags]
public enum SocketType : int
{
    /// <summary>Connection-oriented byte stream (<c>SOCK_STREAM</c>).</summary>
    Stream = 1,
    /// <summary>Connectionless datagrams (<c>SOCK_DGRAM</c>).</summary>
    Datagram = 2,
    /// <summary>Raw protocol interface (<c>SOCK_RAW</c>).</summary>
    Raw = 3,
    /// <summary>Connection-oriented sequenced packets preserving message boundaries (<c>SOCK_SEQPACKET</c>).</summary>
    SeqPacket = 5,
    /// <summary>Set <c>O_NONBLOCK</c> atomically (<c>SOCK_NONBLOCK</c>).</summary>
    NonBlocking = 0x800,
    /// <summary>Set <c>O_CLOEXEC</c> atomically (<c>SOCK_CLOEXEC</c>).</summary>
    CloExec = 0x80000,
}

/// <summary>
/// Shutdown mode for <c>shutdown(2)</c>.
/// </summary>
public enum ShutdownHow : int
{
    /// <summary>Disables further receptions (<c>SHUT_RD</c>).</summary>
    Read = 0,
    /// <summary>Disables further transmissions (<c>SHUT_WR</c>).</summary>
    Write = 1,
    /// <summary>Disables further receptions and transmissions (<c>SHUT_RDWR</c>).</summary>
    ReadWrite = 2,
}

/// <summary>
/// Message flags for <c>sendmsg(2)</c> and <c>recvmsg(2)</c> (<c>MSG_*</c>).
/// </summary>
[Flags]
public enum MsgFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Peek at incoming data without removing it (<c>MSG_PEEK</c>).</summary>
    Peek = 0x02u,
    /// <summary>Indicates payload was truncated (<c>MSG_TRUNC</c>).</summary>
    Trunc = 0x20u,
    /// <summary>Indicates ancillary control data was truncated (<c>MSG_CTRUNC</c>).</summary>
    ControlTrunc = 0x08u,
    /// <summary>Non-blocking operation (<c>MSG_DONTWAIT</c>).</summary>
    DontWait = 0x40u,
    /// <summary>Do not raise <c>SIGPIPE</c> on peer disconnect (<c>MSG_NOSIGNAL</c>).</summary>
    NoSignal = 0x4000u,
    /// <summary>Atomically set <c>O_CLOEXEC</c> on descriptors received via <c>SCM_RIGHTS</c> (<c>MSG_CMSG_CLOEXEC</c>).</summary>
    CmsgCloExec = 0x40000000u,
}

/// <summary>
/// Linux kernel UAPI <c>struct sockaddr_un</c> (110 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SockAddrUn
{
    /// <summary>Maximum path length inside <c>sun_path</c>.</summary>
    public const int MaxPathLength = 108;

    /// <summary>Address family (<c>AF_UNIX = 1</c>).</summary>
    public ushort Family;

    /// <summary>Socket filesystem path or abstract socket name starting with NUL.</summary>
    public fixed byte Path[MaxPathLength];
}

/// <summary>
/// Linux kernel UAPI <c>struct ucred</c> returned by <c>getsockopt(SOL_SOCKET, SO_PEERCRED)</c> (12 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct UCred
{
    /// <summary>Process ID of the socket creator (<c>pid</c>).</summary>
    public readonly int Pid;

    /// <summary>Effective user ID (<c>uid</c>).</summary>
    public readonly uint Uid;

    /// <summary>Effective group ID (<c>gid</c>).</summary>
    public readonly uint Gid;

    /// <summary>Initializes a <see cref="UCred"/> value.</summary>
    public UCred(int pid, uint uid, uint gid)
    {
        Pid = pid;
        Uid = uid;
        Gid = gid;
    }
}

/// <summary>
/// Linux kernel UAPI <c>struct msghdr</c> (56 bytes on 64-bit <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct MsgHdr
{
    /// <summary>Optional peer address pointer (<c>msg_name</c>).</summary>
    public nint Name;
    /// <summary>Peer address length in bytes (<c>msg_namelen</c>).</summary>
    public uint NameLen;
    private uint _pad0;
    /// <summary>Pointer to scatter/gather <see cref="IoVec"/> array (<c>msg_iov</c>).</summary>
    public nint Iov;
    /// <summary>Number of elements in <see cref="Iov"/> (<c>msg_iovlen</c>).</summary>
    public nuint IovLen;
    /// <summary>Pointer to ancillary control message buffer (<c>msg_control</c>).</summary>
    public nint Control;
    /// <summary>Byte length of ancillary control data (<c>msg_controllen</c>).</summary>
    public nuint ControlLen;
    /// <summary>Flags returned on received message (<c>msg_flags</c>).</summary>
    public MsgFlags Flags;
    private uint _pad1;
}

/// <summary>
/// Linux kernel UAPI <c>struct cmsghdr</c> (16 bytes on 64-bit <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CMsgHdr
{
    /// <summary>Total byte length including this header (<c>cmsg_len</c>).</summary>
    public nuint Length;
    /// <summary>Originating protocol level (<c>cmsg_level</c>, for example <c>SOL_SOCKET = 1</c>).</summary>
    public int Level;
    /// <summary>Protocol-specific type (<c>cmsg_type</c>, for example <c>SCM_RIGHTS = 1</c>).</summary>
    public int Type;
}

/// <summary>
/// Result of <see cref="UnixSocket.RecvMsg"/> containing received payload byte count and owned descriptors.
/// </summary>
public sealed class UnixRecvResult : IDisposable
{
    private readonly OwnedFd[] _receivedFds;

    internal UnixRecvResult(int bytesReceived, OwnedFd[] receivedFds, MsgFlags flags)
    {
        BytesReceived = bytesReceived;
        _receivedFds = receivedFds;
        Flags = flags;
    }

    /// <summary>Gets the number of payload bytes written into the caller's buffer.</summary>
    public int BytesReceived { get; }

    /// <summary>Gets the owned file descriptors received via <c>SCM_RIGHTS</c> (all marked <c>O_CLOEXEC</c>).</summary>
    public IReadOnlyList<OwnedFd> ReceivedFds => _receivedFds;

    /// <summary>Gets the returned <c>msg_flags</c>.</summary>
    public MsgFlags Flags { get; }

    /// <summary>Disposes all received <see cref="OwnedFd"/> instances.</summary>
    public void Dispose()
    {
        for (int i = 0; i < _receivedFds.Length; i++)
        {
            _receivedFds[i].Dispose();
        }
    }
}

/// <summary>
/// Linux UNIX domain socket (<c>AF_UNIX</c>) wrappers supporting <c>SOCK_SEQPACKET</c>, <c>SCM_RIGHTS</c> FD passing
/// with mandatory <c>MSG_CMSG_CLOEXEC</c>, <c>SO_PEERCRED</c>, and fail-closed truncation/cleanup handling.
/// </summary>
public static unsafe class UnixSocket
{
    /// <summary><c>SOL_SOCKET</c> socket option level (1 on x86_64 and aarch64).</summary>
    public const int SolSocket = 1;

    /// <summary><c>SO_TYPE</c> socket option (3).</summary>
    public const int SoType = 3;

    /// <summary><c>SO_PEERCRED</c> socket option (17 on x86_64 and aarch64).</summary>
    public const int SoPeerCred = 17;

    /// <summary><c>SO_DOMAIN</c>.</summary>
    public const int SoDomain = 39;

    /// <summary><c>SO_PEEK_OFF</c> socket option (42 on x86_64 and aarch64).</summary>
    public const int SoPeekOff = 42;

    /// <summary><c>SO_COOKIE</c> socket option (57 on x86_64 and aarch64).</summary>
    public const int SoCookie = 57;
    private const int SioCInQ = 0x541B;

    /// <summary><c>SO_PEERPIDFD</c> socket option (77 on x86_64 and aarch64).</summary>
    public const int SoPeerPidFd = 77;

    /// <summary><c>SO_PASSRIGHTS</c> socket option (83 on x86_64 and aarch64, Linux 6.16).</summary>
    public const int SoPassRights = 83;

    /// <summary><c>SCM_RIGHTS</c> ancillary control message type (1).</summary>
    public const int ScmRights = 1;

    /// <summary>Maximum number of file descriptors accepted in a single <see cref="SendMsg"/>/<see cref="RecvMsg"/> call.</summary>
    public const int MaxRightsFds = 253; // Linux SCM_MAX_FD

    /// <summary>Aligns a control message length up to 64-bit (<c>sizeof(size_t)</c> = 8) boundary (<c>CMSG_ALIGN</c>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The length cannot be represented after alignment.</exception>
    public static int CmsgAlign(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, int.MaxValue - 7);
        return (length + 7) & ~7;
    }

    /// <summary>Computes <c>CMSG_SPACE(dataLength)</c> for 64-bit Linux (<c>CMSG_ALIGN(16) + CMSG_ALIGN(dataLength)</c>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The length cannot be represented with its header and padding.</exception>
    public static int CmsgSpace(int dataLength)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dataLength, int.MaxValue - 23);
        return 16 + CmsgAlign(dataLength);
    }

    /// <summary>Computes <c>CMSG_LEN(dataLength)</c> for 64-bit Linux (<c>CMSG_ALIGN(16) + dataLength</c>).</summary>
    /// <exception cref="ArgumentOutOfRangeException">The length is negative or cannot be represented with its header.</exception>
    public static int CmsgLen(int dataLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(dataLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(dataLength, int.MaxValue - 16);
        return 16 + dataLength;
    }

    /// <summary>Creates a new UNIX domain socket via <c>socket(2)</c>.</summary>
    public static LinuxResult<OwnedFd> Socket(SocketType type = SocketType.SeqPacket | SocketType.CloExec)
    {
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Socket, (int)SocketDomain.Unix, (int)type, 0);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>Creates a connected pair of UNIX domain sockets via <c>socketpair(2)</c>.</summary>
    public static LinuxResult<(OwnedFd First, OwnedFd Second)> SocketPair(
        SocketType type = SocketType.SeqPacket | SocketType.CloExec)
    {
        int* fds = stackalloc int[2];
        fds[0] = -1;
        fds[1] = -1;
        nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.SocketPair, (int)SocketDomain.Unix, (int)type, 0, (nint)fds);
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        return LinuxResult<(OwnedFd, OwnedFd)>.Success((new OwnedFd(fds[0]), new OwnedFd(fds[1])));
    }

    /// <summary>
    /// Sets how much can wait in the peer of <paramref name="socketFd"/> beyond <c>net.core.wmem_max</c> with <c>SO_SNDBUFFORCE</c>,
    /// which needs <c>CAP_NET_ADMIN</c>. It is a limit, not an allocation: the kernel doubles it and charges each queued message
    /// with its overhead.
    /// </summary>
    /// <param name="socketFd">The socket that sends.</param>
    /// <param name="bytes">The size in bytes.</param>
    /// <returns><see cref="LinuxResult.Success"/>, or <see cref="LinuxError.OperationNotPermitted"/> without the capability.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is zero or negative.</exception>
    public static LinuxResult SetSendBufferSize(BorrowedFd socketFd, int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        const int SoSndBufForce = 32;
        return LinuxResult.FromRaw(LinuxSyscall.Syscall5(LinuxSyscallId.SetSockOpt, socketFd.RawFd, SolSocket, SoSndBufForce, (nint)(&bytes), sizeof(int)));
    }

    /// <summary>
    /// Sets whether the peer of <paramref name="socketFd"/> can send descriptors to it, with <c>SO_PASSRIGHTS</c>. When it cannot, its <see cref="SendMsg"/> with
    /// descriptors fails with <see cref="LinuxError.OperationNotPermitted"/>. By default it can.
    /// </summary>
    /// <param name="socketFd">The socket that receives.</param>
    /// <param name="isAllowed">Whether descriptors can come.</param>
    /// <returns><see cref="LinuxResult.Success"/>, or <see cref="LinuxError.ProtocolNotAvailable"/> before Linux 6.16.</returns>
    public static LinuxResult SetPassRights(BorrowedFd socketFd, bool isAllowed)
    {
        int value = isAllowed ? 1 : 0;
        return LinuxResult.FromRaw(LinuxSyscall.Syscall5(LinuxSyscallId.SetSockOpt, socketFd.RawFd, SolSocket, SoPassRights, (nint)(&value), sizeof(int)));
    }

    /// <summary>
    /// Sets where the next <see cref="PeekPacket"/> begins, in bytes after the start of the first packet that waits, with <c>SO_PEEK_OFF</c>. After that, each peek goes on behind the one before,
    /// and each packet that is removed moves the place back by its length.
    /// </summary>
    /// <param name="socketFd">The socket that receives. The place belongs to it, and not to the descriptor: all copies and all processes share it.</param>
    /// <param name="offset">The place, or -1 to peek at the first packet each time, which is the default of the kernel.</param>
    /// <returns><see cref="LinuxResult.Success"/>, or the kernel error.</returns>
    public static LinuxResult SetPeekOffset(BorrowedFd socketFd, int offset) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall5(LinuxSyscallId.SetSockOpt, socketFd.RawFd, SolSocket, SoPeekOff, (nint)(&offset), sizeof(int)));

    /// <summary>Gets the number of a socket with <c>SO_COOKIE</c>. All its copies have the same one, and no other socket has it until the machine restarts.</summary>
    /// <param name="socketFd">The socket.</param>
    /// <returns>The number, or the kernel error.</returns>
    public static LinuxResult<ulong> GetCookie(BorrowedFd socketFd)
    {
        ulong cookie = 0;
        uint len = sizeof(ulong);
        nint raw = LinuxSyscall.Syscall5(LinuxSyscallId.GetSockOpt, socketFd.RawFd, SolSocket, SoCookie, (nint)(&cookie), (nint)(&len));
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<ulong>.Success(cookie);
    }

    /// <summary>
    /// Copies the next packet without removing it, and never waits. See <see cref="SetPeekOffset"/> for which one is the next. Descriptors in the packet are left out.
    /// </summary>
    /// <remarks>Like <see cref="ReceivePacket"/>, it reports the end only after the last packet.</remarks>
    /// <param name="socketFd">The <c>SOCK_SEQPACKET</c> socket.</param>
    /// <param name="buffer">Gets the start of the packet.</param>
    /// <returns>
    /// The length of the packet, or 0 at the end of the connection. When it is longer than <paramref name="buffer"/>, the next peek begins in the middle of this packet, unless
    /// <see cref="SetPeekOffset"/> moves the place behind it. The error is <see cref="LinuxError.TryAgain"/> when no packet waits.
    /// </returns>
    public static LinuxResult<int> PeekPacket(BorrowedFd socketFd, Span<byte> buffer)
    {
        LinuxResult<int> result = RecvFrom(socketFd, buffer, MsgFlags.Peek);
        return result.IsError || result.Value > 0 || !HasPeerClosed(socketFd) ? result : RecvFrom(socketFd, buffer, MsgFlags.Peek);
    }

    /// <summary>Receives the next packet with its descriptors, and never waits. It reports the end only after the last packet, which <see cref="RecvMsg"/> alone does not.</summary>
    /// <remarks>
    /// The kernel can report the end too early, and gives the packets that wait to the next calls:
    /// <list type="bullet">
    /// <item><description>When the other side has closed before it has read everything, one call fails with <see cref="LinuxError.ConnectionReset"/>.</description></item>
    /// <item><description>
    /// A call looks first whether a packet waits, and then whether the other side has closed. When the other side sends its last packet and closes in between, the call reports the end.
    /// </description></item>
    /// </list>
    /// </remarks>
    /// <param name="socketFd">The <c>SOCK_SEQPACKET</c> socket.</param>
    /// <param name="buffer">Gets the packet.</param>
    /// <param name="maxFds">How many descriptors a packet can have.</param>
    /// <returns>
    /// The packet. A length of 0 is an empty packet or the end of the connection. The error is <see cref="LinuxError.TryAgain"/> when no packet waits, and the one of <see cref="RecvMsg"/> for a
    /// packet that is too large or has too many descriptors.
    /// </returns>
    public static LinuxResult<UnixRecvResult> ReceivePacket(BorrowedFd socketFd, Span<byte> buffer, int maxFds = 0)
    {
        LinuxResult<UnixRecvResult> result = Receive(socketFd, buffer, maxFds);
        if (result.IsError || result.Value.BytesReceived > 0 || !HasPeerClosed(socketFd)) return result;

        // Nothing new can come any more, so this call sees all packets.
        result.Value.Dispose();
        return Receive(socketFd, buffer, maxFds);

        static LinuxResult<UnixRecvResult> Receive(BorrowedFd socketFd, Span<byte> buffer, int maxFds)
        {
            LinuxResult<UnixRecvResult> result;
            do result = RecvMsg(socketFd, buffer, maxFds, MsgFlags.DontWait);
            while (IsReportedOnce(result.Error));
            return result;
        }
    }

    /// <summary>Removes the first packet that waits, with its descriptors, and never waits.</summary>
    /// <param name="socketFd">The <c>SOCK_SEQPACKET</c> socket.</param>
    /// <returns>The length of the packet, or 0 at the end of the connection. The error is <see cref="LinuxError.TryAgain"/> when no packet waits.</returns>
    public static LinuxResult<int> RemovePacket(BorrowedFd socketFd) => RecvFrom(socketFd, default, MsgFlags.None);

    /// <summary>Gets the length of all packets that wait, also of those that <see cref="PeekPacket"/> has already copied, with <c>SIOCINQ</c>. It changes nothing for other readers.</summary>
    /// <param name="socketFd">The <c>SOCK_SEQPACKET</c> socket.</param>
    /// <returns>The number of bytes, or the kernel error.</returns>
    public static LinuxResult<int> GetWaitingBytes(BorrowedFd socketFd)
    {
        int count = 0;
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Ioctl, socketFd.RawFd, SioCInQ, (nint)(&count));
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success(count);
    }

    /// <summary>Gets whether the other side has closed the connection, so that it sends nothing more. What it has sent before can still wait.</summary>
    /// <param name="socketFd">The connected socket.</param>
    /// <returns><see langword="true"/> if it has closed.</returns>
    public static bool HasPeerClosed(BorrowedFd socketFd)
    {
        Span<PollFd> state = [new PollFd(socketFd, PollEvents.ReadHangUp)];
        return Poll.Wait(state, TimeSpan.Zero).IsSuccess && (state[0].ReturnedEvents & (PollEvents.ReadHangUp | PollEvents.HangUp)) != 0;
    }

    private static LinuxResult<int> RecvFrom(BorrowedFd socketFd, Span<byte> buffer, MsgFlags flags)
    {
        byte nothing = 0;
        fixed (byte* start = buffer)
        {
            nint raw;
            LinuxError err;
            // With MSG_TRUNC, the kernel tells the whole length.
            do raw = LinuxSyscall.Syscall6(LinuxSyscallId.RecvFrom, socketFd.RawFd, (nint)(start is null ? &nothing : start), buffer.Length, (nint)(uint)(flags | MsgFlags.DontWait | MsgFlags.Trunc), 0, 0);
            while (LinuxError.TryGetError(raw, out err) && IsReportedOnce(err));
            return err == LinuxError.None ? LinuxResult<int>.Success((int)raw) : err;
        }
    }

    /// <summary>Gets whether an error says nothing about the packets that wait. The next call gives them.</summary>
    private static bool IsReportedOnce(LinuxError error) => error == LinuxError.Interrupted || error == LinuxError.ConnectionReset;

    /// <summary>Binds a UNIX domain socket to a filesystem path or abstract name (when starting with a NUL byte).</summary>
    public static LinuxResult Bind(BorrowedFd socketFd, ReadOnlySpan<byte> address)
    {
        if (!TryBuildAddress(address, out var addr, out int addrLen))
        {
            return LinuxError.InvalidArgument;
        }

        return LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.Bind, socketFd.RawFd, (nint)(&addr), addrLen));
    }

    /// <summary>Marks a bound UNIX socket as passive via <c>listen(2)</c>.</summary>
    public static LinuxResult Listen(BorrowedFd socketFd, int backlog = 128) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.Listen, socketFd.RawFd, backlog));

    /// <summary>Accepts an incoming connection with atomic flags via <c>accept4(2)</c>.</summary>
    public static LinuxResult<OwnedFd> Accept4(
        BorrowedFd listenFd,
        SocketType flags = SocketType.CloExec)
    {
        nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.Accept4, listenFd.RawFd, 0, 0, (int)(flags & (SocketType.CloExec | SocketType.NonBlocking)));
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>Connects a UNIX socket to a filesystem path or abstract name.</summary>
    public static LinuxResult Connect(BorrowedFd socketFd, ReadOnlySpan<byte> address)
    {
        if (!TryBuildAddress(address, out var addr, out int addrLen))
        {
            return LinuxError.InvalidArgument;
        }

        return LinuxResult.FromRaw(LinuxSyscall.Syscall3(LinuxSyscallId.Connect, socketFd.RawFd, (nint)(&addr), addrLen));
    }

    /// <summary>Shuts down read/write halves of a socket via <c>shutdown(2)</c>.</summary>
    public static LinuxResult Shutdown(BorrowedFd socketFd, ShutdownHow how) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.Shutdown, socketFd.RawFd, (int)how));

    /// <summary>Queries the type of a socket via <c>getsockopt(SOL_SOCKET, SO_TYPE)</c>.</summary>
    /// <param name="socketFd">The descriptor. It can be of any kind.</param>
    /// <returns>The type without flags, or <see cref="LinuxError.NotASocket"/> if the descriptor is something else.</returns>
    public static LinuxResult<SocketType> GetSocketType(BorrowedFd socketFd)
    {
        int type = 0;
        uint len = sizeof(int);
        nint raw = LinuxSyscall.Syscall5(LinuxSyscallId.GetSockOpt, socketFd.RawFd, SolSocket, SoType, (nint)(&type), (nint)(&len));
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<SocketType>.Success((SocketType)type);
    }

    /// <summary>Queries the address family of a socket via <c>getsockopt(SOL_SOCKET, SO_DOMAIN)</c>.</summary>
    /// <param name="socketFd">The descriptor. It can be of any kind.</param>
    /// <returns>The family, also one that <see cref="SocketDomain"/> does not name, or <see cref="LinuxError.NotASocket"/> if the descriptor is something else.</returns>
    public static LinuxResult<SocketDomain> GetSocketDomain(BorrowedFd socketFd)
    {
        int domain = 0;
        uint len = sizeof(int);
        nint raw = LinuxSyscall.Syscall5(LinuxSyscallId.GetSockOpt, socketFd.RawFd, SolSocket, SoDomain, (nint)(&domain), (nint)(&len));
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<SocketDomain>.Success((SocketDomain)domain);
    }

    /// <summary>Queries whether a socket is or was connected to another one, via <c>getpeername(2)</c>.</summary>
    /// <param name="socketFd">The descriptor. It can be of any kind.</param>
    /// <returns>
    /// <see langword="false"/> for a socket that listens or was never connected. It stays <see langword="true"/> when the other side has closed. The error is <see cref="LinuxError.NotASocket"/> if the descriptor is something else.
    /// </returns>
    public static LinuxResult<bool> HasPeer(BorrowedFd socketFd)
    {
        // The address does not matter. With a length of 0, the kernel writes nothing.
        byte address = 0;
        int length = 0;
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.GetPeerName, socketFd.RawFd, (nint)(&address), (nint)(&length));
        if (!LinuxError.TryGetError(raw, out var err)) return LinuxResult<bool>.Success(true);
        return err == LinuxError.NotConnected ? LinuxResult<bool>.Success(false) : err;
    }

    /// <summary>
    /// Queries peer process credentials via <c>getsockopt(SOL_SOCKET, SO_PEERCRED)</c>.
    /// Note: on a <c>socketpair</c>, <c>SO_PEERCRED</c> reflects the creator, not a later inheriting child.
    /// </summary>
    public static LinuxResult<UCred> GetPeerCredentials(BorrowedFd socketFd)
    {
        UCred cred = default;
        uint len = (uint)sizeof(UCred);
        nint raw = LinuxSyscall.Syscall5(
            LinuxSyscallId.GetSockOpt,
            socketFd.RawFd,
            SolSocket,
            SoPeerCred,
            (nint)(&cred),
            (nint)(&len));
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        return len == sizeof(UCred) ? LinuxResult<UCred>.Success(cred) : LinuxError.ProtocolError;
    }

    /// <summary>
    /// Opens a pidfd of the peer process via <c>getsockopt(SOL_SOCKET, SO_PEERPIDFD)</c>. Like <see cref="GetPeerCredentials"/>,
    /// it names the process that connected or created the socket, not one that inherited it.
    /// </summary>
    /// <param name="socketFd">The connected socket.</param>
    /// <returns>The pidfd, which is <c>CLOEXEC</c>, or the kernel error.</returns>
    public static LinuxResult<OwnedFd> GetPeerPidFd(BorrowedFd socketFd)
    {
        int pidFd = -1;
        uint len = sizeof(int);
        nint raw = LinuxSyscall.Syscall5(
            LinuxSyscallId.GetSockOpt,
            socketFd.RawFd,
            SolSocket,
            SoPeerPidFd,
            (nint)(&pidFd),
            (nint)(&len));
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<OwnedFd>.Success(new OwnedFd(pidFd));
    }

    /// <summary>
    /// Sends a payload and optional file descriptors via <c>sendmsg(2)</c> with <c>SCM_RIGHTS</c> and <c>MSG_NOSIGNAL</c>.
    /// </summary>
    public static LinuxResult<int> SendMsg(
        BorrowedFd socketFd,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<BorrowedFd> fds = default,
        MsgFlags flags = MsgFlags.NoSignal)
    {
        if (fds.Length > MaxRightsFds)
        {
            return LinuxError.InvalidArgument;
        }

        int cmsgBufSize = fds.IsEmpty ? 0 : CmsgSpace(fds.Length * sizeof(int));
        Span<byte> cmsgBuf = cmsgBufSize == 0
            ? Span<byte>.Empty
            : (cmsgBufSize <= 256 ? stackalloc byte[cmsgBufSize] : new byte[cmsgBufSize]);
        cmsgBuf.Clear();

        if (!fds.IsEmpty)
        {
            WriteRightsControlMessage(cmsgBuf, fds);
        }

        byte dummyByte = 0;
        fixed (byte* pPayload = payload)
        fixed (byte* pCtrl = cmsgBuf)
        {
            IoVec iov = new()
            {
                Base = payload.IsEmpty ? (nint)(&dummyByte) : (nint)pPayload,
                Length = (nuint)payload.Length,
            };

            MsgHdr hdr = new()
            {
                Iov = (nint)(&iov),
                IovLen = 1,
                Control = cmsgBufSize == 0 ? 0 : (nint)pCtrl,
                ControlLen = (nuint)cmsgBufSize,
            };

            nint raw = LinuxSyscall.Syscall3(
                LinuxSyscallId.SendMsg,
                socketFd.RawFd,
                (nint)(&hdr),
                (nint)(uint)(flags | MsgFlags.NoSignal));
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
        }
    }

    /// <summary>
    /// Receives a payload and optional <c>SCM_RIGHTS</c> descriptors via <c>recvmsg(2)</c>.
    /// Always enforces <c>MSG_CMSG_CLOEXEC</c>, rejects <c>MSG_TRUNC</c> / <c>MSG_CTRUNC</c> and malformed control data,
    /// and automatically closes all received FDs on every error or rejection path.
    /// </summary>
    /// <remarks>
    /// The sender chooses the descriptors, and the last close of some files waits. So the thread pool closes all of them, also the rejected ones: see <see cref="OwnedFd.ClosesInBackground"/>.
    /// </remarks>
    public static LinuxResult<UnixRecvResult> RecvMsg(
        BorrowedFd socketFd,
        Span<byte> payloadBuffer,
        int maxFds = 16,
        MsgFlags flags = MsgFlags.None)
    {
        if (maxFds is < 0 or > MaxRightsFds)
        {
            return LinuxError.InvalidArgument;
        }

        int cmsgBufSize = maxFds == 0 ? 0 : CmsgSpace(maxFds * sizeof(int));
        // Alignment padding can fit another descriptor. Reserve space for every possible
        // integer in the control buffer BEFORE receiving any owned kernel resources.
        Span<int> rawFds = stackalloc int[cmsgBufSize / sizeof(int)];
        Span<byte> cmsgBuf = cmsgBufSize == 0
            ? Span<byte>.Empty
            : (cmsgBufSize <= 256 ? stackalloc byte[cmsgBufSize] : new byte[cmsgBufSize]);
        cmsgBuf.Clear();

        byte dummyByte = 0;
        MsgHdr hdr;
        nint raw;

        fixed (byte* pPayload = payloadBuffer)
        fixed (byte* pCtrl = cmsgBuf)
        {
            IoVec iov = new()
            {
                Base = payloadBuffer.IsEmpty ? (nint)(&dummyByte) : (nint)pPayload,
                Length = (nuint)payloadBuffer.Length,
            };

            hdr = new MsgHdr
            {
                Iov = (nint)(&iov),
                IovLen = 1,
                Control = cmsgBufSize == 0 ? 0 : (nint)pCtrl,
                ControlLen = (nuint)cmsgBufSize,
            };

            // Always enforce MSG_CMSG_CLOEXEC to prevent FD leakage across exec.
            raw = LinuxSyscall.Syscall3(
                LinuxSyscallId.RecvMsg,
                socketFd.RawFd,
                (nint)(&hdr),
                (nint)(uint)(flags | MsgFlags.CmsgCloExec));
        }

        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        int actualCtrlLen = (int)Math.Min((ulong)hdr.ControlLen, (ulong)cmsgBuf.Length);
        ReadOnlySpan<byte> receivedCtrl = cmsgBuf.Slice(0, actualCtrlLen);

        // Extract every raw FD first so we can deterministically close all of them on any rejection.
        bool validControl = TryParseRightsControlMessage(receivedCtrl, rawFds, out int fdCount, out bool overflowed);

        if ((hdr.Flags & (MsgFlags.Trunc | MsgFlags.ControlTrunc)) != 0 ||
            raw > payloadBuffer.Length || hdr.ControlLen > (nuint)cmsgBuf.Length)
        {
            CloseInBackground(rawFds.Slice(0, fdCount));
            return LinuxError.MessageTooLong;
        }

        if (!validControl || overflowed || fdCount > maxFds)
        {
            CloseInBackground(rawFds.Slice(0, fdCount));
            return LinuxError.BadMessage;
        }

        if (fdCount == 0)
        {
            return LinuxResult<UnixRecvResult>.Success(new UnixRecvResult((int)raw, [], hdr.Flags));
        }

        OwnedFd[] owned = [];
        int constructed = 0;
        try
        {
            owned = new OwnedFd[fdCount];
            for (int i = 0; i < fdCount; i++)
            {
                if (rawFds[i] < 0)
                {
                    CloseRemaining(owned, constructed, rawFds.Slice(0, fdCount), i);
                    return LinuxError.BadMessage;
                }

                owned[i] = new OwnedFd(rawFds[i]) { ClosesInBackground = true };
                constructed++;
            }
            return LinuxResult<UnixRecvResult>.Success(new UnixRecvResult((int)raw, owned, hdr.Flags));
        }
        catch
        {
            CloseRemaining(owned, constructed, rawFds.Slice(0, fdCount), constructed);
            throw;
        }
    }

    /// <summary>
    /// Encodes an <c>SCM_RIGHTS</c> ancillary control message into <paramref name="destination"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">Too many descriptors were supplied.</exception>
    /// <exception cref="ArgumentException">The destination is too small.</exception>
    public static void WriteRightsControlMessage(Span<byte> destination, ReadOnlySpan<BorrowedFd> fds)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fds.Length, MaxRightsFds);
        int dataBytes = fds.Length * sizeof(int);
        int space = CmsgSpace(dataBytes);
        if (destination.Length < space)
        {
            throw new ArgumentException($"Destination buffer must be at least {space} bytes.", nameof(destination));
        }

        destination.Slice(0, space).Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(destination.Slice(0, 8), (ulong)CmsgLen(dataBytes));
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(8, 4), SolSocket);
        BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(12, 4), ScmRights);

        int dataOffset = CmsgAlign(16);
        for (int i = 0; i < fds.Length; i++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(destination.Slice(dataOffset + (i * 4), 4), fds[i].RawFd);
        }
    }

    /// <summary>
    /// Parses a Linux 64-bit <c>msg_control</c> buffer without taking ownership or closing descriptors.
    /// Use <see cref="RecvMsg"/> when receiving owned kernel descriptors.
    /// </summary>
    /// <param name="controlData">The received <c>msg_control</c> byte slice.</param>
    /// <param name="destinationFds">Destination buffer receiving extracted raw FD integers.</param>
    /// <param name="fdCount">Number of FDs written into <paramref name="destinationFds"/>.</param>
    /// <param name="overflowed">Set to <see langword="true"/> if more FDs were present than fit in <paramref name="destinationFds"/>.</param>
    /// <returns><see langword="true"/> if control message framing is structurally valid; otherwise <see langword="false"/>.</returns>
    public static bool TryParseRightsControlMessage(
        ReadOnlySpan<byte> controlData,
        Span<int> destinationFds,
        out int fdCount,
        out bool overflowed)
    {
        fdCount = 0;
        overflowed = false;
        int offset = 0;
        int headerAligned = CmsgAlign(16);
        bool valid = true;

        while (offset < controlData.Length)
        {
            if (controlData.Length - offset < headerAligned)
            {
                return false;
            }

            ulong cmsgLen64 = BinaryPrimitives.ReadUInt64LittleEndian(controlData.Slice(offset, 8));
            int level = BinaryPrimitives.ReadInt32LittleEndian(controlData.Slice(offset + 8, 4));
            int type = BinaryPrimitives.ReadInt32LittleEndian(controlData.Slice(offset + 12, 4));

            if (cmsgLen64 < (ulong)headerAligned)
            {
                return false;
            }

            bool truncated = cmsgLen64 > (ulong)(controlData.Length - offset);
            int cmsgLen = truncated ? controlData.Length - offset : (int)cmsgLen64;
            int dataLen = cmsgLen - headerAligned;

            // SCM_PIDFD (4) also installs an FD. This API only supports SCM_RIGHTS,
            // but must collect unsupported PIDFDs for RecvMsg's rejection cleanup.
            if (level == SolSocket && (type == ScmRights || type == 4))
            {
                if (type != ScmRights) valid = false;
                if ((dataLen % sizeof(int)) != 0)
                {
                    valid = false;
                }

                int count = dataLen / sizeof(int);
                int dataStart = offset + headerAligned;
                for (int i = 0; i < count; i++)
                {
                    int fd = BinaryPrimitives.ReadInt32LittleEndian(controlData.Slice(dataStart + (i * 4), 4));
                    if (fdCount < destinationFds.Length)
                    {
                        destinationFds[fdCount++] = fd;
                    }
                    else
                    {
                        overflowed = true;
                    }
                }
            }

            if (truncated) return false;
            long step = ((long)cmsgLen + 7) & ~7L;
            if (step > controlData.Length - offset)
            {
                // Last cmsg may omit trailing alignment padding in some kernels.
                offset += cmsgLen;
                break;
            }

            offset += (int)step;
        }

        return valid;
    }

    private static bool TryBuildAddress(ReadOnlySpan<byte> address, out SockAddrUn addr, out int addrLen)
    {
        addr = default;
        addrLen = 0;
        if (address.IsEmpty)
        {
            return false;
        }

        addr.Family = (ushort)SocketDomain.Unix;
        bool isAbstract = address[0] == 0;
        if (isAbstract)
        {
            if (address.Length > SockAddrUn.MaxPathLength)
            {
                return false;
            }

            fixed (byte* dst = addr.Path)
            {
                address.CopyTo(new Span<byte>(dst, SockAddrUn.MaxPathLength));
            }

            addrLen = 2 + address.Length;
            return true;
        }

        if (address.Length >= SockAddrUn.MaxPathLength || address.IndexOf((byte)0) >= 0)
        {
            return false;
        }

        fixed (byte* dst = addr.Path)
        {
            address.CopyTo(new Span<byte>(dst, SockAddrUn.MaxPathLength));
            dst[address.Length] = 0;
        }

        addrLen = 2 + address.Length + 1;
        return true;
    }

    private static void CloseInBackground(ReadOnlySpan<int> fds)
    {
        for (int i = 0; i < fds.Length; i++)
        {
            if (fds[i] >= 0) new OwnedFd(fds[i]) { ClosesInBackground = true }.Dispose();
        }
    }

    private static void CloseRemaining(OwnedFd[] owned, int constructed, ReadOnlySpan<int> rawFds, int fromIndex)
    {
        for (int i = 0; i < constructed; i++)
        {
            owned[i].Dispose();
        }

        CloseInBackground(rawFds.Slice(fromIndex));
    }
}
