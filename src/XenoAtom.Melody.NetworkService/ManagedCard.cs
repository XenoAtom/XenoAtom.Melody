// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.NetworkService;

/// <summary>
/// One network card: it compares what the card should have with what the kernel says, and changes the difference. So it does not matter who has changed something, or when the service
/// was started.
/// </summary>
/// <param name="link">The card.</param>
/// <param name="kernel">The kernel.</param>
/// <param name="fixedAddress">The fixed address, or <see langword="null"/> when DHCP gives one.</param>
/// <param name="dhcp">The client for DHCP, or <see langword="null"/> with a fixed address.</param>
/// <param name="log">Where refused changes are reported.</param>
internal sealed class ManagedCard(RtLink link, INetworkKernel kernel, FixedAddress? fixedAddress, DhcpClient? dhcp, Logger log) : IDisposable
{
    // A cable that is out for a moment, or a switch that starts again, does not change anything.
    private static readonly TimeSpan s_cableGrace = TimeSpan.FromSeconds(10);

    // The packets of IPv6 need this. A server that names a smaller one would only make everything slow.
    private const int MinMtu = 1280;

    private const uint FirstMetric = 100;

    private RtLink _link = link;
    private TimeSpan _cableLost;
    private bool _isUpdated;
    private int _appliedConfirmations;
    private string? _refusal;
    private bool _isDisposed;

    /// <summary>What the card should have.</summary>
    private sealed record Wanted(IPv4 Address, int PrefixLength, uint Seconds, IPv4? Gateway, int Mtu, RtProtocol Protocol);

    /// <summary>Gets the index of the card in the kernel.</summary>
    public int Index => _link.Index;

    /// <summary>Gets the name of the card.</summary>
    public string Name => _link.Name;

    /// <summary>Gets the hardware address of the card.</summary>
    public PhysicalAddress HardwareAddress => _link.HardwareAddress;

    /// <summary>Gets the client for DHCP, or <see langword="null"/> with a fixed address.</summary>
    public DhcpClient? Dhcp => dhcp;

    /// <summary>Gets the fixed address, or <see langword="null"/> when DHCP gives one.</summary>
    public FixedAddress? FixedAddress => fixedAddress;

    /// <summary>Gets or sets why the settings of the card are not used, or <see langword="null"/>.</summary>
    public string? SettingProblem { get; set; }

    /// <summary>Gets whether the card is switched on. Some never are, such as one for Wi-Fi without its firmware.</summary>
    public bool IsUp => _link.Flags.HasFlag(InterfaceFlags.Up);

    /// <summary>Gets whether something is connected to the card.</summary>
    public bool HasCable { get; private set; }

    /// <summary>Gets whether the card counts as connected: it has a cable, or had one some seconds ago.</summary>
    public bool IsConnected { get; private set; }

    /// <summary>Gets when <see cref="Update"/> has something to do, or <see langword="null"/>.</summary>
    public TimeSpan? NextStep
    {
        get
        {
            TimeSpan? next = dhcp?.NextStep;
            if (HasCable || !IsConnected) return next;
            TimeSpan end = _cableLost + s_cableGrace;
            return next < end ? next : end;
        }
    }

    /// <summary>Gets whether the service manages a card: one for a cable, and not the loopback.</summary>
    public static bool IsManaged(RtLink link) => link.HardwareType == RtLink.Ethernet && link.HardwareAddress.GetAddressBytes().Length == 6 && !link.Flags.HasFlag(InterfaceFlags.Loopback);

    /// <summary>Writes a hardware address in the usual notation, such as <c>52:54:00:12:34:56</c>.</summary>
    public static string Format(PhysicalAddress address) => string.Join(':', address.GetAddressBytes().Select(static part => part.ToString("x2")));

    /// <summary>Brings the card to where it should be.</summary>
    /// <param name="link">The card now.</param>
    /// <param name="network">The network now.</param>
    /// <param name="now">The time.</param>
    /// <param name="send">Sends a message of the client for DHCP.</param>
    /// <returns>Whether the kernel has changed something, so that <paramref name="network"/> is old.</returns>
    public bool Update(RtLink link, KernelNetwork network, TimeSpan now, Action<ManagedCard, DhcpSend> send)
    {
        ObjectDisposedException.ThrowIf(_isDisposed, this);
        _link = link;
        _refusal = null;
        UpdateCable(now);
        bool isChanged = !link.Flags.HasFlag(InterfaceFlags.Up) && Try(kernel.SetUp(Index), "switch it on");
        while (dhcp?.Step(now) is { } message) send(this, message);
        return isChanged | UpdateAddress(network, now);
    }

    /// <summary>Gets whether the card reaches other networks.</summary>
    public bool IsOnline(KernelNetwork network) => IsConnected && (IsOnline(network, AddressFamily.InterNetwork) || IsOnline(network, AddressFamily.InterNetworkV6));

    /// <summary>Finds what the kernel does not have yet of what the card should have, or what it still has although it should not.</summary>
    /// <param name="network">The network now.</param>
    /// <param name="now">The time.</param>
    /// <returns>The first difference, for a person, or <see langword="null"/>. It has no address: a trial fails with it, and System logs why, but never the value of a setting.</returns>
    public string? FindDifference(KernelNetwork network, TimeSpan now)
    {
        Wanted? wanted = GetWanted(now);
        RtAddress[] addresses = [.. GetAddresses(network)];
        if (wanted is null && addresses.Length > 0) return $"{Name} still has an address.";
        if (wanted is not null && !IsUp) return $"{Name} is not switched on.";
        if (wanted is not null && (addresses is not [var address] || (address.Flags & (RtAddressFlags.Tentative | RtAddressFlags.Duplicate)) != 0
            || !IsWanted(address, wanted) || (address.ValidSeconds == RtAddress.Forever) != (wanted.Seconds == DhcpLease.Forever))) return $"{Name} does not have its address.";

        RtRoute? route = GetWantedRoute(wanted);
        RtRoute[] routes = [.. GetDefaultRoutes(network, AddressFamily.InterNetwork)];
        if (route is null && routes.Length > 0) return $"{Name} still has a router.";
        return route is null || (routes is [var only] && only == route) ? null : $"{Name} does not have its router.";
    }

    /// <summary>Describes the card for the clients of the service.</summary>
    public NetworkCard Describe(KernelNetwork network)
    {
        // An IPv6 address counts when the kernel has made sure that nobody else has it.
        RtAddress[] addresses = [.. network.Addresses.Where(address => address.LinkIndex == Index && (address.Flags & (RtAddressFlags.Tentative | RtAddressFlags.Duplicate)) == 0)];
        bool hasIPv4 = addresses.Any(static address => address.Address.AddressFamily == AddressFamily.InterNetwork);
        RtRoute? route = GetDefaultRoutes(network, AddressFamily.InterNetwork).MinBy(static route => route.Metric);
        string[] problems = [.. new[] { _refusal, dhcp?.Problem, SettingProblem }.OfType<string>()];
        return new NetworkCard(
            Name,
            Format(HardwareAddress),
            HasCable,
            [.. addresses.OrderBy(static address => address.Address.AddressFamily == AddressFamily.InterNetworkV6).Select(static address => $"{address.Address}/{address.PrefixLength}")],
            route?.Gateway?.ToString(),
            !hasIPv4 ? null : dhcp is null ? "setting" : "dhcp",
            problems.Length == 0 ? null : string.Join(" ", problems));
    }

    /// <inheritdoc />
    public void Dispose() => _isDisposed = true;

    private void UpdateCable(TimeSpan now)
    {
        bool hadCable = HasCable;
        HasCable = _link.Flags.HasFlag(InterfaceFlags.LowerUp);
        if (HasCable && !hadCable)
        {
            IsConnected = true;

            // At the first time, the client may already have the address from before a restart of the service.
            if (_isUpdated || dhcp?.Lease is null) dhcp?.Connect(now);
        }
        else if (!HasCable && hadCable)
        {
            _cableLost = now;
        }

        if (!HasCable && (!_isUpdated || (IsConnected && now - _cableLost >= s_cableGrace)))
        {
            IsConnected = false;
            dhcp?.Disconnect();
        }

        _isUpdated = true;
    }

    private bool UpdateAddress(KernelNetwork network, TimeSpan now)
    {
        Wanted? wanted = GetWanted(now);
        bool isChanged = false;
        RtAddress? current = null;

        // First what has to go: with the first address of a network, the kernel would also remove a new one of the same network.
        foreach (RtAddress address in GetAddresses(network))
        {
            if (wanted is not null && IsWanted(address, wanted)) current = address;
            else isChanged |= Try(kernel.RemoveAddress(address), $"remove the address {address.Address}", LinuxError.AddressNotAvailable);
        }

        if (wanted is null) return UpdateRoute(network, route: null) | isChanged;

        // The time of the kernel is only changed when a server has given more, or when the address came from a setting and now from DHCP, or the other way around.
        int confirmations = dhcp?.Confirmations ?? 0;
        if (current is null || confirmations != _appliedConfirmations || (current.ValidSeconds == RtAddress.Forever) != (wanted.Seconds == DhcpLease.Forever))
        {
            if (!Try(kernel.ReplaceAddress(new RtAddress(Index, wanted.Address.ToIPAddress(), wanted.PrefixLength) { ValidSeconds = wanted.Seconds }), $"set the address {wanted.Address}/{wanted.PrefixLength}"))
                return isChanged;
            _appliedConfirmations = confirmations;
            isChanged = true;
        }

        return UpdateRoute(network, GetWantedRoute(wanted)) | isChanged;
    }

    private IEnumerable<RtAddress> GetAddresses(KernelNetwork network) => network.Addresses.Where(address => address.LinkIndex == Index && address.Address.AddressFamily == AddressFamily.InterNetwork);

    private static bool IsWanted(RtAddress address, Wanted wanted) => address.PrefixLength == wanted.PrefixLength && IPv4.TryConvert(address.Address, out IPv4 value) && value == wanted.Address;

    private Wanted? GetWanted(TimeSpan now)
    {
        if (fixedAddress is not null)
        {
            (IPv4 address, int prefixLength) = fixedAddress.GetAddress();
            return new Wanted(address, prefixLength, DhcpLease.Forever, fixedAddress.GetGateway(), 0, RtProtocol.Static);
        }
        if (dhcp?.Lease is not { } lease) return null;
        uint seconds = dhcp.GetRemainingSeconds(now);
        return seconds == 0 ? null : new Wanted(lease.Address, lease.PrefixLength, seconds, lease.Gateway, lease.Mtu, RtProtocol.Dhcp);
    }

    private RtRoute? GetWantedRoute(Wanted? wanted) => wanted?.Gateway is { } gateway && IsConnected && dhcp is null or { State: DhcpState.Online } ? CreateRoute(wanted, gateway) : null;

    // With several cards, the first one is preferred.
    private RtRoute CreateRoute(Wanted wanted, IPv4 gateway) => new(Index, IPAddress.Any, 0, gateway.ToIPAddress())
    {
        Metric = FirstMetric + (uint)Index,
        Protocol = wanted.Protocol,
        Source = wanted.Address.ToIPAddress(),
        Mtu = wanted.Mtu >= MinMtu && wanted.Mtu < _link.Mtu ? wanted.Mtu : 0,
        IsGatewayOnLink = !gateway.IsInNetworkOf(wanted.Address, wanted.PrefixLength),
    };

    private bool UpdateRoute(KernelNetwork network, RtRoute? route)
    {
        bool isChanged = false;
        bool isThere = false;
        foreach (RtRoute other in GetDefaultRoutes(network, AddressFamily.InterNetwork))
        {
            // One with the same metric is replaced below, without a moment in between.
            if (other == route) isThere = true;
            else if (other.Metric != route?.Metric) isChanged |= Try(kernel.RemoveRoute(other), $"remove the route to {other.Gateway}", LinuxError.NoSuchProcess);
        }

        return route is not null && !isThere ? Try(kernel.ReplaceRoute(route), $"set the route to {route.Gateway}") | isChanged : isChanged;
    }

    private IEnumerable<RtRoute> GetDefaultRoutes(KernelNetwork network, AddressFamily family) =>
        network.Routes.Where(route => route.LinkIndex == Index && route.IsDefault && route.Destination.AddressFamily == family);

    // With the scope "link" (253) or "host" (254), an address is only known on the cable or in this machine.
    private bool IsOnline(KernelNetwork network, AddressFamily family) =>
        GetDefaultRoutes(network, family).Any(static route => route.Gateway is not null)
        && network.Addresses.Any(address => address.LinkIndex == Index && address.Address.AddressFamily == family && address.Scope < 253
            && (address.Flags & (RtAddressFlags.Tentative | RtAddressFlags.Duplicate)) == 0);

    /// <summary>Checks the answer to a change.</summary>
    /// <returns>Whether the kernel has done it.</returns>
    private bool Try(LinuxResult result, string change, LinuxError accepted = default)
    {
        if (result.IsSuccess) return true;
        if (result.Error == accepted) return false;
        _refusal ??= $"The kernel refused to {change}: {result.Error}.";
        log.Debug($"{Name}: the kernel refused to {change}: {result.Error}");
        return false;
    }
}
