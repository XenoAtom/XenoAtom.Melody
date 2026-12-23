using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// Linux Netlink protocol families (<c>NETLINK_*</c>).
/// </summary>
public enum NetlinkProtocol : int
{
    /// <summary>Routing and link configuration (<c>NETLINK_ROUTE</c> = 0).</summary>
    Route = 0,
    /// <summary>Kernel object hotplug uevents (<c>NETLINK_KOBJECT_UEVENT</c> = 15).</summary>
    KObjectUevent = 15,
}

/// <summary>
/// Standard Netlink message header flags (<c>NLM_F_*</c>).
/// </summary>
[Flags]
public enum NetlinkMessageFlags : ushort
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Request message (<c>NLM_F_REQUEST</c>).</summary>
    Request = 0x0001,
    /// <summary>Multipart message terminated by <c>NLMSG_DONE</c> (<c>NLM_F_MULTI</c>).</summary>
    Multi = 0x0002,
    /// <summary>Request acknowledgement (<c>NLM_F_ACK</c>).</summary>
    Ack = 0x0004,
    /// <summary>In an answer: something changed while the kernel made the list (<c>NLM_F_DUMP_INTR</c>).</summary>
    DumpInterrupted = 0x0010,
    /// <summary>Return root of table (<c>NLM_F_ROOT</c>).</summary>
    Root = 0x0100,
    /// <summary>Return all matching entries (<c>NLM_F_MATCH</c>).</summary>
    Match = 0x0200,
    /// <summary>Dump complete table (<c>NLM_F_DUMP</c> = <see cref="Root"/> | <see cref="Match"/>).</summary>
    Dump = Root | Match,
    /// <summary>In a request for a new object: replace an existing one (<c>NLM_F_REPLACE</c>). It has the value of <see cref="Root"/>.</summary>
    Replace = 0x0100,
    /// <summary>In a request for a new object: create it when it does not exist (<c>NLM_F_CREATE</c>).</summary>
    Create = 0x0400,
}

/// <summary>
/// Linux kernel UAPI <c>struct sockaddr_nl</c> (12 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SockAddrNl
{
    /// <summary>Address family (<c>AF_NETLINK = 16</c>).</summary>
    public ushort Family;
    /// <summary>Padding (must be 0).</summary>
    public ushort Pad;
    /// <summary>Port ID (<c>nl_pid</c>; <c>0</c> = kernel or kernel-assigned on bind).</summary>
    public uint Pid;
    /// <summary>Multicast groups bitmask (<c>nl_groups</c>).</summary>
    public uint Groups;
}

/// <summary>
/// Linux kernel UAPI <c>struct nlmsghdr</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct NlMsgHdr
{
    /// <summary>No-op message type (<c>NLMSG_NOOP</c>).</summary>
    public const ushort TypeNoop = 1;
    /// <summary>Error / acknowledgement message type (<c>NLMSG_ERROR</c>).</summary>
    public const ushort TypeError = 2;
    /// <summary>End of multipart dump (<c>NLMSG_DONE</c>).</summary>
    public const ushort TypeDone = 3;
    /// <summary>Data lost / overrun (<c>NLMSG_OVERRUN</c>).</summary>
    public const ushort TypeOverrun = 4;

    /// <summary>Length of message including header (<c>nlmsg_len</c>).</summary>
    public uint Length;
    /// <summary>Message content type (<c>nlmsg_type</c>).</summary>
    public ushort Type;
    /// <summary>Additional flags (<c>nlmsg_flags</c>).</summary>
    public NetlinkMessageFlags Flags;
    /// <summary>Sequence number (<c>nlmsg_seq</c>).</summary>
    public uint Seq;
    /// <summary>Sending process port ID (<c>nlmsg_pid</c>).</summary>
    public uint Pid;

    /// <summary>Aligns a Netlink length up to the 4-byte <c>NLMSG_ALIGNTO</c> boundary.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The length is negative or cannot be aligned in an <see cref="int"/>.</exception>
    public static int Align(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, int.MaxValue - 3);
        return (length + 3) & ~3;
    }
}

/// <summary>
/// Linux kernel UAPI <c>struct nlmsgerr</c> (20 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct NlMsgError
{
    /// <summary>Negative errno value, or <c>0</c> for an ACK (<c>error</c>).</summary>
    public int Error;
    /// <summary>Header of the message that caused the error or ACK (<c>msg</c>).</summary>
    public NlMsgHdr Msg;
}

/// <summary>
/// Linux Netlink socket wrappers for uevents (<c>NETLINK_KOBJECT_UEVENT</c>) and routing/link control (<c>NETLINK_ROUTE</c>).
/// </summary>
public static unsafe class NetlinkSocket
{
    /// <summary><c>SO_RCVBUFFORCE</c> socket option (33 on x86_64 and aarch64).</summary>
    public const int SoRcvBufForce = 33;

    /// <summary>
    /// Creates and binds a Netlink socket for <paramref name="protocol"/> and multicast <paramref name="groups"/>.
    /// </summary>
    public static LinuxResult<OwnedFd> Create(
        NetlinkProtocol protocol,
        uint groups = 0,
        bool nonBlocking = true)
    {
        SocketType type = SocketType.Raw | SocketType.CloExec;
        if (nonBlocking)
        {
            type |= SocketType.NonBlocking;
        }

        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.Socket, (int)SocketDomain.Netlink, (int)type, (int)protocol);
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        var fd = new OwnedFd((int)raw);
        var addr = new SockAddrNl
        {
            Family = (ushort)SocketDomain.Netlink,
            Pad = 0,
            Pid = 0,
            Groups = groups,
        };

        using (var lease = fd.Borrow())
        {
            nint bindRaw = LinuxSyscall.Syscall3(LinuxSyscallId.Bind, lease.RawFd, (nint)(&addr), sizeof(SockAddrNl));
            if (LinuxError.TryGetError(bindRaw, out var bindErr))
            {
                fd.Dispose();
                return bindErr;
            }
        }

        return LinuxResult<OwnedFd>.Success(fd);
    }

    /// <summary>Sends a Netlink request message to the kernel (<c>nl_pid = 0</c>).</summary>
    public static LinuxResult<int> SendToKernel(BorrowedFd socketFd, ReadOnlySpan<byte> message, MsgFlags flags = MsgFlags.None)
    {
        if (message.IsEmpty)
        {
            return LinuxError.InvalidArgument;
        }

        var dest = new SockAddrNl
        {
            Family = (ushort)SocketDomain.Netlink,
            Pid = 0,
            Groups = 0,
        };

        fixed (byte* pMsg = message)
        {
            nint raw = LinuxSyscall.Syscall6(
                LinuxSyscallId.SendTo,
                socketFd.RawFd,
                (nint)pMsg,
                message.Length,
                (nint)(uint)(flags | MsgFlags.NoSignal),
                (nint)(&dest),
                sizeof(SockAddrNl));
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
        }
    }

    /// <summary>
    /// Sets the size of the receive queue beyond <c>net.core.rmem_max</c> with <c>SO_RCVBUFFORCE</c>, which needs
    /// <c>CAP_NET_ADMIN</c>. It is a limit, not an allocation: the kernel doubles it and charges each queued message with its overhead.
    /// </summary>
    /// <param name="socketFd">The Netlink socket.</param>
    /// <param name="bytes">The size in bytes.</param>
    /// <returns><see cref="LinuxResult.Success"/>, or <see cref="LinuxError.OperationNotPermitted"/> without the capability.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bytes"/> is zero or negative.</exception>
    public static LinuxResult SetReceiveBufferSize(BorrowedFd socketFd, int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        return LinuxResult.FromRaw(LinuxSyscall.Syscall5(
            LinuxSyscallId.SetSockOpt,
            socketFd.RawFd,
            UnixSocket.SolSocket,
            SoRcvBufForce,
            (nint)(&bytes),
            sizeof(int)));
    }

    /// <summary>Receives a Netlink datagram into <paramref name="buffer"/> and returns the sender's <see cref="SockAddrNl"/>.</summary>
    /// <returns>
    /// The length of the datagram, or an error. Only <see cref="LinuxError.TryAgain"/> means that the queue is empty.
    /// <see cref="LinuxError.NoBufferSpace"/> reports a multicast overrun. Keep reading: the kernel silently drops
    /// subsequent broadcasts until the queue empties. <see cref="LinuxError.MessageTooLong"/> means the datagram did not
    /// fit. Its sender is still returned and the datagram consumed unless <see cref="MsgFlags.Peek"/> was requested.
    /// </returns>
    public static LinuxResult<int> Receive(
        BorrowedFd socketFd,
        Span<byte> buffer,
        out SockAddrNl sender,
        MsgFlags flags = MsgFlags.None)
    {
        sender = default;
        if (buffer.IsEmpty)
        {
            return LinuxError.InvalidArgument;
        }

        uint addrLen = (uint)sizeof(SockAddrNl);
        fixed (byte* pBuf = buffer)
        fixed (SockAddrNl* pSender = &sender)
        {
            nint raw = LinuxSyscall.Syscall6(
                LinuxSyscallId.RecvFrom,
                socketFd.RawFd,
                (nint)pBuf,
                buffer.Length,
                (nint)(uint)(flags | MsgFlags.Trunc),
                (nint)pSender,
                (nint)(&addrLen));
            if (LinuxError.TryGetError(raw, out var err)) return err;
            if (raw > buffer.Length) return LinuxError.MessageTooLong;
            if (addrLen != sizeof(SockAddrNl) || sender.Family != (ushort)SocketDomain.Netlink)
                return LinuxError.ProtocolError;
            return LinuxResult<int>.Success((int)raw);
        }
    }
}
