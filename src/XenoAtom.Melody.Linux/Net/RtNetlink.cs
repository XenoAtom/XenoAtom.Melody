using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// Linux network interface flags (<c>IFF_*</c>).
/// </summary>
[Flags]
public enum InterfaceFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Interface is administratively up (<c>IFF_UP</c>).</summary>
    Up = 1u << 0,
    /// <summary>Loopback network interface (<c>IFF_LOOPBACK</c>).</summary>
    Loopback = 1u << 3,
    /// <summary>Interface resources allocated and running (<c>IFF_RUNNING</c>).</summary>
    Running = 1u << 6,
    /// <summary>The cable is plugged in (<c>IFF_LOWER_UP</c>).</summary>
    LowerUp = 1u << 16,
}

/// <summary>
/// Linux kernel UAPI <c>struct ifinfomsg</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct IfInfoMsg
{
    /// <summary>Address family (<c>AF_UNSPEC = 0</c>).</summary>
    public byte Family;
    private byte _pad;
    /// <summary>Device hardware type (<c>ifi_type</c>).</summary>
    public ushort Type;
    /// <summary>Interface index (<c>ifi_index</c>; loopback <c>lo</c> is typically index 1).</summary>
    public int Index;
    /// <summary>Device flags (<c>ifi_flags</c>).</summary>
    public InterfaceFlags Flags;
    /// <summary>Flags change mask (<c>ifi_change</c>).</summary>
    public InterfaceFlags Change;
}

/// <summary>
/// Linux kernel UAPI <c>struct rtattr</c> (4 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RtAttr
{
    /// <summary>Total attribute length including header (<c>rta_len</c>).</summary>
    public ushort Length;
    /// <summary>Attribute type (<c>rta_type</c>).</summary>
    public ushort Type;

    /// <summary>Aligns an attribute length up to the 4-byte <c>RTA_ALIGNTO</c> boundary.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The length is negative or cannot be aligned in an <see cref="int"/>.</exception>
    public static int Align(int length) => NlMsgHdr.Align(length);
}

/// <summary>
/// Minimal <c>NETLINK_ROUTE</c> (rtnetlink) helper for bringing up the loopback (<c>lo</c>) interface in V1 namespaces.
/// </summary>
public static unsafe class RtNetlink
{
    /// <summary><c>RTM_NEWLINK</c> rtnetlink message type (16).</summary>
    public const ushort RtmNewLink = 16;

    /// <summary><c>RTM_GETLINK</c> rtnetlink message type (18).</summary>
    public const ushort RtmGetLink = 18;

    /// <summary><c>IFLA_IFNAME</c> link attribute type (3).</summary>
    public const ushort IflaIfName = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct SetLinkRequest
    {
        public NlMsgHdr Header;
        public IfInfoMsg IfInfo;
    }

    /// <summary>
    /// Brings up the specified network interface index by sending an <c>RTM_NEWLINK</c> request with
    /// <c>IFF_UP</c> and waiting for the kernel <c>NLMSG_ERROR</c> acknowledgement.
    /// </summary>
    /// <param name="interfaceIndex">The kernel network interface index (for example <c>1</c> for <c>lo</c>).</param>
    /// <returns><see cref="LinuxResult.Success"/> on success or a <see cref="LinuxError"/>.</returns>
    public static LinuxResult SetInterfaceUp(int interfaceIndex)
    {
        if (interfaceIndex <= 0)
        {
            return LinuxError.InvalidArgument;
        }

        var sockRes = NetlinkSocket.Create(NetlinkProtocol.Route, groups: 0, nonBlocking: false);
        if (sockRes.IsError)
        {
            return sockRes.Error;
        }

        using var sock = sockRes.Value;
        using var lease = sock.Borrow();

        const uint seq = 1u;
        var req = new SetLinkRequest
        {
            Header = new NlMsgHdr
            {
                Length = (uint)sizeof(SetLinkRequest),
                Type = RtmNewLink,
                Flags = NetlinkMessageFlags.Request | NetlinkMessageFlags.Ack,
                Seq = seq,
                Pid = 0,
            },
            IfInfo = new IfInfoMsg
            {
                Family = 0, // AF_UNSPEC
                Index = interfaceIndex,
                Flags = InterfaceFlags.Up,
                Change = InterfaceFlags.Up,
            },
        };

        var sendRes = NetlinkSocket.SendToKernel(lease.Fd, new ReadOnlySpan<byte>(&req, sizeof(SetLinkRequest)));
        if (sendRes.IsError)
        {
            return sendRes.Error;
        }

        Span<byte> ackBuf = stackalloc byte[256];
        var recvRes = NetlinkSocket.Receive(lease.Fd, ackBuf, out var sender);
        if (recvRes.IsError)
        {
            return recvRes.Error;
        }

        if (sender.Pid != 0 || recvRes.Value < sizeof(NlMsgHdr) + sizeof(int))
        {
            return LinuxError.ProtocolError;
        }

        return ParseAckResponse(ackBuf.Slice(0, recvRes.Value), seq);
    }

    /// <summary>
    /// Brings up the loopback (<c>lo</c>) network interface (interface index 1 in Linux network namespaces) via <c>RTM_NEWLINK</c>.
    /// </summary>
    public static LinuxResult BringUpLoopback() => SetInterfaceUp(interfaceIndex: 1);

    /// <summary>
    /// Parses a Netlink <c>NLMSG_ERROR</c> acknowledgement response for <paramref name="expectedSeq"/>.
    /// </summary>
    public static LinuxResult ParseAckResponse(ReadOnlySpan<byte> response, uint expectedSeq)
    {
        if (response.Length < sizeof(NlMsgHdr) + sizeof(int))
        {
            return LinuxError.ProtocolError;
        }

        fixed (byte* p = response)
        {
            var hdr = *(NlMsgHdr*)p;
            if (hdr.Type != NlMsgHdr.TypeError || hdr.Seq != expectedSeq ||
                hdr.Length < sizeof(NlMsgHdr) + sizeof(int) || hdr.Length > response.Length)
            {
                return LinuxError.ProtocolError;
            }

            int errCode = *(int*)(p + sizeof(NlMsgHdr));
            if (errCode == 0)
            {
                return LinuxResult.Success;
            }

            return errCode is < 0 and >= -LinuxError.MaxKernelErrno
                ? new LinuxError(-errCode)
                : LinuxError.ProtocolError;
        }
    }
}
