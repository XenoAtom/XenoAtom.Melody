using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// Linux kernel UAPI <c>struct ifaddrmsg</c> (8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct IfAddrMsg
{
    /// <summary>Address family: 2 for IPv4, 10 for IPv6 (<c>ifa_family</c>).</summary>
    public byte Family;
    /// <summary>Length of the prefix (<c>ifa_prefixlen</c>).</summary>
    public byte PrefixLength;
    /// <summary>The low 8 bits of the flags (<c>ifa_flags</c>).</summary>
    public byte Flags;
    /// <summary>Scope of the address (<c>ifa_scope</c>).</summary>
    public byte Scope;
    /// <summary>Index of the card (<c>ifa_index</c>).</summary>
    public uint Index;
}

/// <summary>
/// Linux kernel UAPI <c>struct ifa_cacheinfo</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct IfaCacheInfo
{
    /// <summary>Seconds in which the address is preferred (<c>ifa_prefered</c>).</summary>
    public uint Preferred;
    /// <summary>Seconds until the kernel removes the address (<c>ifa_valid</c>).</summary>
    public uint Valid;
    /// <summary>When the address was created, in hundredths of seconds (<c>cstamp</c>).</summary>
    public uint Created;
    /// <summary>When the address was updated, in hundredths of seconds (<c>tstamp</c>).</summary>
    public uint Updated;
}

/// <summary>
/// Linux kernel UAPI <c>struct rtmsg</c> (12 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RtMsg
{
    /// <summary>Address family: 2 for IPv4, 10 for IPv6 (<c>rtm_family</c>).</summary>
    public byte Family;
    /// <summary>Length of the destination prefix (<c>rtm_dst_len</c>).</summary>
    public byte DestinationLength;
    /// <summary>Length of the source prefix (<c>rtm_src_len</c>).</summary>
    public byte SourceLength;
    /// <summary>Type of service (<c>rtm_tos</c>).</summary>
    public byte TypeOfService;
    /// <summary>Routing table, or 252 when only the attribute <c>RTA_TABLE</c> has it (<c>rtm_table</c>).</summary>
    public byte Table;
    /// <summary>Who created the route (<c>rtm_protocol</c>).</summary>
    public RtProtocol Protocol;
    /// <summary>Distance to the destination (<c>rtm_scope</c>).</summary>
    public byte Scope;
    /// <summary>Type of the route (<c>rtm_type</c>).</summary>
    public byte Type;
    /// <summary>Flags (<c>rtm_flags</c>).</summary>
    public uint Flags;
}

/// <summary>
/// Who created a route (<c>RTPROT_*</c>).
/// </summary>
public enum RtProtocol : byte
{
    /// <summary>Not known (<c>RTPROT_UNSPEC</c>).</summary>
    Unspecified = 0,
    /// <summary>The kernel, for the network of an address (<c>RTPROT_KERNEL</c>).</summary>
    Kernel = 2,
    /// <summary>A route added at the boot (<c>RTPROT_BOOT</c>).</summary>
    Boot = 3,
    /// <summary>The administrator (<c>RTPROT_STATIC</c>).</summary>
    Static = 4,
    /// <summary>A router message of IPv6 (<c>RTPROT_RA</c>).</summary>
    RouterAdvertisement = 9,
    /// <summary>A DHCP client (<c>RTPROT_DHCP</c>).</summary>
    Dhcp = 16,
}

/// <summary>
/// State of an address (<c>IFA_F_*</c>).
/// </summary>
[Flags]
public enum RtAddressFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Another address of the same network is the primary one. The kernel removes this one with it (<c>IFA_F_SECONDARY</c>).</summary>
    Secondary = 0x01,
    /// <summary>Another computer has the same address (<c>IFA_F_DADFAILED</c>).</summary>
    Duplicate = 0x08,
    /// <summary>The preferred time is over (<c>IFA_F_DEPRECATED</c>).</summary>
    Deprecated = 0x20,
    /// <summary>The kernel still checks that no other computer has the address (<c>IFA_F_TENTATIVE</c>).</summary>
    Tentative = 0x40,
    /// <summary>The address never ends (<c>IFA_F_PERMANENT</c>).</summary>
    Permanent = 0x80,
}

/// <summary>
/// A network card, as the kernel describes it.
/// </summary>
/// <param name="Index">The index of the card.</param>
/// <param name="Name">The name of the card, such as <c>eth0</c>.</param>
/// <param name="HardwareType">The type of the hardware (<c>ARPHRD_*</c>): <see cref="Ethernet"/>, or 772 for the loopback.</param>
/// <param name="HardwareAddress">The hardware address. It is empty for a card without one.</param>
/// <param name="Flags">The flags of the card.</param>
/// <param name="Mtu">The largest packet in bytes, or 0 when the kernel did not tell it.</param>
public sealed record RtLink(int Index, string Name, ushort HardwareType, PhysicalAddress HardwareAddress, InterfaceFlags Flags, int Mtu)
{
    /// <summary>The <see cref="HardwareType"/> of an Ethernet card (<c>ARPHRD_ETHER</c>).</summary>
    public const ushort Ethernet = 1;

    private const ushort AttributeAddress = 1; // IFLA_ADDRESS
    private const ushort AttributeMtu = 4;     // IFLA_MTU
    private const int MaxNameLength = 15;      // IFNAMSIZ - 1

    /// <summary>Reads the payload of an <c>RTM_NEWLINK</c> message.</summary>
    /// <param name="payload">What follows the header of the message.</param>
    /// <param name="link">The card.</param>
    /// <returns><see langword="false"/> when the payload does not describe a card.</returns>
    public static bool TryParse(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out RtLink? link)
    {
        link = null;
        if (!MemoryMarshal.TryRead(payload, out IfInfoMsg message) || message.Index <= 0) return false;

        string? name = null;
        var address = PhysicalAddress.None;
        var mtu = 0;
        var attributes = new RtAttrReader(payload[Unsafe.SizeOf<IfInfoMsg>()..]);
        while (attributes.TryRead(out var type, out var value))
        {
            switch (type)
            {
                case RtNetlink.IflaIfName:
                    var end = value.IndexOf((byte)0);
                    if (end is < 1 or > MaxNameLength) return false;
                    name = Encoding.UTF8.GetString(value[..end]);
                    break;
                case AttributeAddress:
                    address = new PhysicalAddress(value.ToArray());
                    break;
                case AttributeMtu when value.Length == sizeof(uint):
                    mtu = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(value), int.MaxValue);
                    break;
            }
        }

        if (attributes.IsMalformed || name is null) return false;
        link = new RtLink(message.Index, name, message.Type, address, message.Flags, mtu);
        return true;
    }
}

/// <summary>
/// An address of a network card.
/// </summary>
/// <param name="LinkIndex">The index of the card.</param>
/// <param name="Address">The address, IPv4 or IPv6.</param>
/// <param name="PrefixLength">The length of the prefix of its network.</param>
public sealed record RtAddress(int LinkIndex, IPAddress Address, int PrefixLength)
{
    /// <summary>The number of seconds of an address that never ends.</summary>
    public const uint Forever = uint.MaxValue;

    internal const ushort AttributeAddress = 1;   // IFA_ADDRESS
    internal const ushort AttributeLocal = 2;     // IFA_LOCAL
    internal const ushort AttributeBroadcast = 4; // IFA_BROADCAST
    internal const ushort AttributeCacheInfo = 6; // IFA_CACHEINFO
    private const ushort AttributeFlags = 8;      // IFA_FLAGS

    /// <summary>
    /// Gets the seconds until the kernel removes the address. The default is <see cref="Forever"/>.
    /// </summary>
    public uint ValidSeconds { get; init; } = Forever;

    /// <summary>
    /// Gets the scope: 0 for an address that is known everywhere, 253 for one that is only valid on its cable, 254 for this machine.
    /// </summary>
    public byte Scope { get; init; }

    /// <summary>
    /// Gets the state of the address. It is only read, never written.
    /// </summary>
    public RtAddressFlags Flags { get; init; }

    /// <summary>Reads the payload of an <c>RTM_NEWADDR</c> message.</summary>
    /// <param name="payload">What follows the header of the message.</param>
    /// <param name="address">The address.</param>
    /// <returns><see langword="false"/> when the payload does not describe an IPv4 or IPv6 address.</returns>
    public static bool TryParse(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out RtAddress? address)
    {
        address = null;
        if (!MemoryMarshal.TryRead(payload, out IfAddrMsg message) || message.Index is 0 or > int.MaxValue) return false;

        var length = RtFamily.GetAddressLength(message.Family);
        if (length == 0 || message.PrefixLength > length * 8) return false;

        IPAddress? local = null;
        IPAddress? peer = null;
        var valid = Forever;
        uint flags = message.Flags;
        var attributes = new RtAttrReader(payload[Unsafe.SizeOf<IfAddrMsg>()..]);
        while (attributes.TryRead(out var type, out var value))
        {
            switch (type)
            {
                case AttributeLocal when value.Length == length:
                    local = new IPAddress(value);
                    break;
                case AttributeAddress when value.Length == length:
                    peer = new IPAddress(value);
                    break;
                case AttributeCacheInfo when MemoryMarshal.TryRead(value, out IfaCacheInfo info):
                    valid = info.Valid;
                    break;
                case AttributeFlags when value.Length == sizeof(uint):
                    flags = BinaryPrimitives.ReadUInt32LittleEndian(value);
                    break;
            }
        }

        // An address of a cable between two computers has both. Then IFA_ADDRESS is the other end.
        if (attributes.IsMalformed || (local ?? peer) is not { } own) return false;
        address = new RtAddress((int)message.Index, own, message.PrefixLength) { ValidSeconds = valid, Scope = message.Scope, Flags = (RtAddressFlags)flags };
        return true;
    }
}

/// <summary>
/// A route of the main table to one network card.
/// </summary>
/// <param name="LinkIndex">The index of the card.</param>
/// <param name="Destination">The network that the route leads to. The default route has <see cref="IPAddress.Any"/> or <see cref="IPAddress.IPv6Any"/>.</param>
/// <param name="PrefixLength">The length of the prefix of <paramref name="Destination"/>, 0 for the default route.</param>
/// <param name="Gateway">The router, or <see langword="null"/> when the network is on the cable of the card.</param>
public sealed record RtRoute(int LinkIndex, IPAddress Destination, int PrefixLength, IPAddress? Gateway)
{
    internal const byte MainTable = 254;               // RT_TABLE_MAIN
    internal const byte TypeUnicast = 1;               // RTN_UNICAST
    internal const byte ScopeLink = 253;               // RT_SCOPE_LINK
    internal const byte ScopeNowhere = 255;            // RT_SCOPE_NOWHERE
    internal const uint FlagOnLink = 4;                // RTNH_F_ONLINK
    internal const ushort AttributeDestination = 1;    // RTA_DST
    internal const ushort AttributeLink = 4;           // RTA_OIF
    internal const ushort AttributeGateway = 5;        // RTA_GATEWAY
    internal const ushort AttributeMetric = 6;         // RTA_PRIORITY
    internal const ushort AttributeSource = 7;         // RTA_PREFSRC
    internal const ushort AttributeMetrics = 8;        // RTA_METRICS
    internal const ushort AttributeMetricsMtu = 2;     // RTAX_MTU
    private const ushort AttributeTable = 15;          // RTA_TABLE
    private const uint FlagCloned = 0x200;             // RTM_F_CLONED

    /// <summary>Gets the cost of the route. The kernel takes the route with the lowest one.</summary>
    public uint Metric { get; init; }

    /// <summary>Gets who created the route.</summary>
    public RtProtocol Protocol { get; init; } = RtProtocol.Static;

    /// <summary>Gets the own address that new connections use, or <see langword="null"/> when the kernel chooses it.</summary>
    public IPAddress? Source { get; init; }

    /// <summary>Gets the largest packet of the route in bytes, or 0 for the one of the card.</summary>
    public int Mtu { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="Gateway"/> is on the cable of the card, although no address of the card is in its network.
    /// </summary>
    public bool IsGatewayOnLink { get; init; }

    /// <summary>Gets a value indicating whether this is the default route, for everything that has no other route.</summary>
    public bool IsDefault => PrefixLength == 0;

    /// <summary>Reads the payload of an <c>RTM_NEWROUTE</c> message.</summary>
    /// <param name="payload">What follows the header of the message.</param>
    /// <param name="route">The route.</param>
    /// <returns><see langword="false"/> when the payload does not describe a route of the main table to one card.</returns>
    public static bool TryParse(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out RtRoute? route)
    {
        route = null;
        if (!MemoryMarshal.TryRead(payload, out RtMsg message) || message.Type != TypeUnicast || (message.Flags & FlagCloned) != 0) return false;

        var length = RtFamily.GetAddressLength(message.Family);
        if (length == 0 || message.DestinationLength > length * 8) return false;

        uint table = message.Table;
        uint link = 0;
        uint metric = 0;
        var mtu = 0;
        IPAddress? destination = null;
        IPAddress? gateway = null;
        IPAddress? source = null;
        var attributes = new RtAttrReader(payload[Unsafe.SizeOf<RtMsg>()..]);
        while (attributes.TryRead(out var type, out var value))
        {
            switch (type)
            {
                case AttributeTable when value.Length == sizeof(uint):
                    table = BinaryPrimitives.ReadUInt32LittleEndian(value);
                    break;
                case AttributeLink when value.Length == sizeof(uint):
                    link = BinaryPrimitives.ReadUInt32LittleEndian(value);
                    break;
                case AttributeMetric when value.Length == sizeof(uint):
                    metric = BinaryPrimitives.ReadUInt32LittleEndian(value);
                    break;
                case AttributeDestination when value.Length == length:
                    destination = new IPAddress(value);
                    break;
                case AttributeGateway when value.Length == length:
                    gateway = new IPAddress(value);
                    break;
                case AttributeSource when value.Length == length:
                    source = new IPAddress(value);
                    break;
                case AttributeMetrics:
                    if (!TryReadMtu(value, out mtu)) return false;
                    break;
            }
        }

        if (attributes.IsMalformed || table != MainTable || link is 0 or > int.MaxValue) return false;
        if (destination is null)
        {
            if (message.DestinationLength != 0) return false;
            destination = length == 4 ? IPAddress.Any : IPAddress.IPv6Any;
        }

        route = new RtRoute((int)link, destination, message.DestinationLength, gateway)
        {
            Metric = metric,
            Protocol = message.Protocol,
            Source = source,
            Mtu = mtu,
            IsGatewayOnLink = (message.Flags & FlagOnLink) != 0,
        };
        return true;
    }

    private static bool TryReadMtu(ReadOnlySpan<byte> metrics, out int mtu)
    {
        mtu = 0;
        var attributes = new RtAttrReader(metrics);
        while (attributes.TryRead(out var type, out var value))
        {
            if (type == AttributeMetricsMtu && value.Length == sizeof(uint)) mtu = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(value), int.MaxValue);
        }

        return !attributes.IsMalformed;
    }
}

/// <summary>
/// The address families of Linux. Those of .NET have other numbers.
/// </summary>
internal static class RtFamily
{
    private const byte IPv4 = 2;  // AF_INET
    private const byte IPv6 = 10; // AF_INET6

    /// <summary>Gets the number of bytes of an address, or 0 for a family that is neither IPv4 nor IPv6.</summary>
    public static int GetAddressLength(byte family) => family switch
    {
        IPv4 => 4,
        IPv6 => 16,
        _ => 0,
    };

    /// <summary>Gets the number of the kernel for the family of an address.</summary>
    public static byte Get(IPAddress address) => address.AddressFamily == AddressFamily.InterNetworkV6 ? IPv6 : IPv4;
}
