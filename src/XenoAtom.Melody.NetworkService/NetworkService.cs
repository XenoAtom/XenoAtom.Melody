// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.NetworkService;

/// <summary>
/// Gives each network card an address, and all services the servers that find names. Its end changes nothing: the addresses and routes are in the kernel, and the next start takes them over.
/// </summary>
[MelodyService("melody.network", Start = ServiceStart.Boot)]
[UseNetwork(Listen = [68])]
[UseKernelRight(KernelRight.ManageNetwork)]
[UseStateDirectory]
[SetsCondition(AddressCondition)]
[UseSetting(NetworkSettings.AddressName, "A fixed address for the first network card, such as 192.168.1.50/24. Empty: an address from DHCP.", Default = "")]
[UseSetting(NetworkSettings.GatewayName, "The address of the router, for a fixed address.", Default = "")]
[UseSetting(NetworkSettings.DnsName, "The addresses of up to three name servers, separated by commas. Empty: those of DHCP.", Default = "")]
internal sealed class NetworkService(ServiceContext context, TimeProvider time) : INetwork, IServiceStart
{
    /// <summary>The condition that is true while a card reaches other networks.</summary>
    internal const string AddressCondition = "network.address";

    /// <summary>The file in <see cref="RunDirectory"/> with the name servers.</summary>
    internal const string ResolverFileName = "resolv.conf";

    private static readonly TimeSpan s_afterError = TimeSpan.FromSeconds(1);

    // These delays are only against a flood: of events by a loose cable or many routers, and of packets by a stranger. So they are not measured with the clock of a test.
    private static readonly TimeSpan s_afterEvent = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan s_afterFlood = TimeSpan.FromMilliseconds(10);
    private const int FloodLength = 32;

    // The longest time that a timer is set to. It then looks again.
    private static readonly TimeSpan s_maxDelay = TimeSpan.FromHours(1);

    private readonly long _origin = time.GetTimestamp();
    private readonly Watched<NetworkState> _state = new(new(IsOnline: false, [], [], []));
    private readonly List<ManagedCard> _cards = [];
    private readonly Dictionary<ManagedCard, IDhcpSocket> _sockets = [];
    private readonly Dictionary<string, string> _reports = [];
    private NetworkSettings _settings = null!;
    private LeaseFile _leases = null!;
    private ITimer _timer = null!;
    private KernelNetwork _network = KernelNetwork.Empty;
    private bool _isNetworkOld;
    private string? _resolver;

    /// <summary>Gets the access to the kernel. A test replaces it.</summary>
    internal INetworkKernel Kernel { get; init; } = new NetworkKernel(context.Loop);

    /// <summary>Gets the directory that all services with a network see. System creates it.</summary>
    internal string RunDirectory { get; init; } = "/run/melody/network";

    /// <summary>Gets the name that DHCP servers show for this machine.</summary>
    internal string? HostName { get; init; } = GetHostName(Environment.MachineName);

    // The time since the start of the service. The time of day may jump.
    private TimeSpan Now => time.GetElapsedTime(_origin);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _settings = NetworkSettings.Read(context.GetSetting);
        if (_settings.Problem is not null) context.Log.Warn(_settings.Problem);
        _leases = new LeaseFile(Path.Combine(context.StateDirectory, "leases.json"));
        if (_leases.Load() is { } failure) context.Log.Warn($"The last addresses cannot be read, so the cards may get others: {failure.Message}");

        _timer = time.CreateTimer(_ => Update(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _network = Kernel.Read().ThrowIfError("Read the network cards");
        Update();
        context.RunInBackground(WatchKernelAsync);
        context.RunInBackground(SetConditionAsync);
        return Task.CompletedTask;
    }

    public Task<NetworkState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(_state.Value);

    public IAsyncEnumerable<NetworkState> WatchStateAsync(CancellationToken cancellationToken) => _state.WatchAsync(cancellationToken);

    /// <summary>Gets the name of the machine if it can be a name in a network.</summary>
    internal static string? GetHostName(string name) =>
        name.Length is > 0 and <= 63 && name != "localhost" && name.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-') && name[0] != '-' && name[^1] != '-' ? name : null;

    private async Task WatchKernelAsync(CancellationToken stopping)
    {
        while (true)
        {
            await Kernel.WaitForChangeAsync(stopping);
            _isNetworkOld = true;
            Update();
            await Task.Delay(s_afterEvent, stopping);
        }
    }

    private async Task SetConditionAsync(CancellationToken stopping)
    {
        bool isOnline = false;
        await foreach (NetworkState state in _state.WatchAsync(stopping))
        {
            if (state.IsOnline == isOnline) continue;
            isOnline = state.IsOnline;
            await context.SetConditionAsync(AddressCondition, isOnline, stopping);
        }
    }

    private bool TryReadKernel()
    {
        LinuxResult<KernelNetwork> network = Kernel.Read();
        if (network.IsSuccess) _network = network.Value;
        _isNetworkOld = network.IsError;
        Report("kernel", network.IsSuccess ? null : $"The network cards cannot be read: {network.Error}.");
        return network.IsSuccess;
    }

    /// <summary>Does everything that is due, for all cards. It is called when something has happened: a change in the kernel, a packet, or the time of a card.</summary>
    private void Update()
    {
        TimeSpan now = Now;
        if (_isNetworkOld) TryReadKernel();
        for (int i = 0; i < 3; i++)
        {
            UpdateCards(now);
            bool isChanged = false;
            foreach (ManagedCard card in _cards) isChanged |= card.Update(_network.Links.First(link => link.Index == card.Index), _network, now, Send);

            // The answer of the kernel is what counts. When there is still a difference, its event brings the next update.
            if (!isChanged || !TryReadKernel()) break;
        }

        Publish();
        Schedule();
    }

    /// <summary>Creates the cards that are new, and forgets those that are gone.</summary>
    private void UpdateCards(TimeSpan now)
    {
        RtLink[] links = [.. _network.Links.Where(ManagedCard.IsManaged).OrderBy(static link => link.Index)];
        int fixedIndex = _settings.Address is not null && links.Length > 0 ? links[0].Index : 0;

        for (int i = _cards.Count - 1; i >= 0; i--)
        {
            ManagedCard card = _cards[i];
            if (links.Any(link => link.Index == card.Index && link.HardwareAddress.Equals(card.HardwareAddress)) && card.Dhcp is null == (card.Index == fixedIndex)) continue;
            _cards.RemoveAt(i);
            card.Dispose();
            if (_sockets.Remove(card, out IDhcpSocket? socket)) socket.Dispose();
            _reports.Remove(card.Name);
        }

        foreach (RtLink link in links)
        {
            if (_cards.Any(card => card.Index == link.Index)) continue;
            _cards.Add(link.Index == fixedIndex ? new ManagedCard(link, Kernel, _settings, dhcp: null, context.Log) : new ManagedCard(link, Kernel, settings: null, CreateDhcpClient(link, now), context.Log));
        }
    }

    private DhcpClient CreateDhcpClient(RtLink link, TimeSpan now)
    {
        var client = new DhcpClient(link.HardwareAddress, HostName, static () => BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(sizeof(uint))));
        DhcpLease? saved = _leases.Find(link.HardwareAddress);

        // The card still has the address from before a restart of the service. One that never ends is only from DHCP when it was saved.
        foreach (RtAddress address in _network.Addresses.Where(address => address.LinkIndex == link.Index))
        {
            if (!IPv4.TryConvert(address.Address, out IPv4 value)) continue;
            bool isSaved = saved?.Address == value && saved.PrefixLength == address.PrefixLength;
            if (!isSaved && address.ValidSeconds == RtAddress.Forever) continue;

            RtRoute? route = _network.Routes.FirstOrDefault(route => route.LinkIndex == link.Index && route.IsDefault && route.Protocol == RtProtocol.Dhcp);
            DhcpLease lease = isSaved ? saved! : new DhcpLease { Address = value, PrefixLength = address.PrefixLength, Gateway = IPv4.TryConvert(route?.Gateway, out IPv4 gateway) ? gateway : null };
            client.Adopt(address.ValidSeconds == RtAddress.Forever ? lease : lease with
            {
                Seconds = address.ValidSeconds,
                RenewalSeconds = address.ValidSeconds / 2,
                RebindingSeconds = (uint)(address.ValidSeconds * 7UL / 8),
            }, now);
            return client;
        }

        if (saved is not null) client.Remember(saved.Address);
        return client;
    }

    private void Send(ManagedCard card, DhcpSend send)
    {
        try
        {
            if (!_sockets.TryGetValue(card, out IDhcpSocket? socket))
            {
                socket = Kernel.OpenDhcpSocket(card.Name);
                _sockets.Add(card, socket);
                context.RunInBackground(stopping => ReceiveAsync(card, socket, stopping));
            }

            socket.Send(send.Message.ToBytes(), send.Destination);
            context.Log.Debug($"{card.Name}: sent {send.Message.Type} to {send.Destination.ToString()}");
        }
        catch (SocketException exception)
        {
            // The client asks again, as if the message was lost on its way.
            context.Log.Debug($"{card.Name}: {send.Message.Type} was not sent: {exception.Message}");
        }
    }

    private async Task ReceiveAsync(ManagedCard card, IDhcpSocket socket, CancellationToken stopping)
    {
        // One byte more than the longest message, so that a longer one is not taken for one that was cut.
        byte[] buffer = new byte[DhcpMessage.MaxLength + 1];
        int ignored = 0;
        while (true)
        {
            int length;
            try
            {
                length = await socket.ReceiveAsync(buffer, stopping);
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                if (!_sockets.ContainsKey(card)) return;
                await Task.Delay(s_afterError, stopping);
                continue;
            }

            if (!_sockets.ContainsKey(card)) return;
            if (DhcpMessage.TryParse(buffer.AsSpan(0, length), out DhcpMessage? message) && card.Dhcp!.Receive(message, Now))
            {
                ignored = 0;
                Update();
            }
            else if (++ignored % FloodLength == 0)
            {
                await Task.Delay(s_afterFlood, stopping);
            }
        }
    }

    private void Publish()
    {
        foreach (ManagedCard card in _cards)
        {
            if (card.Dhcp is { IsConfirmed: true, Lease: { } lease } && _leases.Save(card.HardwareAddress, lease) is { } failure)
                context.Log.Warn($"The address of {card.Name} cannot be saved, so it may get another one after a restart: {failure.Message}");
        }

        DhcpLease[] leases = [.. _cards.Select(static card => card.Dhcp?.Lease).OfType<DhcpLease>()];
        string[] dnsServers = _settings.DnsServers.Length > 0 ? _settings.DnsServers : GetServers(static lease => lease.DnsServers, DhcpLease.MaxDnsServers);
        WriteResolver(dnsServers);

        // After the file, so that who hears that the network is there can use names.
        _state.Value = new NetworkState(
            _cards.Any(card => card.IsOnline(_network)),
            [.. _cards.Select(card => card.Describe(_network))],
            dnsServers,
            GetServers(static lease => lease.TimeServers, DhcpLease.MaxTimeServers));

        for (int i = 0; i < _cards.Count; i++) ReportCard(_cards[i], _state.Value.Cards[i]);

        string[] GetServers(Func<DhcpLease, IPv4[]> get, int count) => [.. leases.SelectMany(get).Distinct().Take(count).Select(static server => server.ToString())];
    }

    private void WriteResolver(string[] servers)
    {
        // After a restart without the file of leases, the servers are only known when DHCP has answered. Until then the file of the previous process is right.
        if (servers.Length == 0 && _cards.Any(static card => card.Dhcp is { IsConfirmed: false, Lease: not null })) return;

        var content = new StringBuilder("# Written by melody.network. Changes are lost.\n");
        foreach (string server in servers) content.Append("nameserver ").Append(server).Append('\n');
        string resolver = content.ToString();
        if (resolver == _resolver) return;

        try
        {
            // The rename gives a reader either the old file or the new one.
            string path = Path.Combine(RunDirectory, ResolverFileName);
            File.WriteAllText(path + ".new", resolver);
            File.Move(path + ".new", path, overwrite: true);
            _resolver = resolver;
            Report("resolver", null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Report("resolver", $"The name servers cannot be written, so the other services find no names: {exception.Message}");
        }
    }

    // A loose cable, or an IPv6 address that comes and goes, writes nothing: who wants to know it watches the state.
    private void ReportCard(ManagedCard card, NetworkCard state)
    {
        string? address = state.Source is null ? null : state.Addresses[0];
        string text = !card.IsConnected ? "no cable"
            : address is null ? "no address"
            : state.Gateway is null ? $"{address} ({state.Source})"
            : $"{address} ({state.Source}), router {state.Gateway}";
        if (state.Problem is null) Report(card.Name, $"{card.Name}: {text}", isProblem: false);
        else Report(card.Name, $"{card.Name}: {text}. {state.Problem}");
    }

    /// <summary>Writes a message to the log, if it is another one than the last one with this name.</summary>
    private void Report(string name, string? message, bool isProblem = true)
    {
        if (message == _reports.GetValueOrDefault(name)) return;
        if (message is null)
        {
            _reports.Remove(name);
            return;
        }

        _reports[name] = message;
        if (isProblem) context.Log.Warn(message);
        else context.Log.Info(message);
    }

    private void Schedule()
    {
        TimeSpan? next = _cards.Min(static card => card.NextStep);

        // The events went with the read that failed, so perhaps no other one comes.
        if (_isNetworkOld && !(next < Now + s_afterError)) next = Now + s_afterError;
        if (next is null)
        {
            _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return;
        }

        // Timers count whole milliseconds. Rounded up, so that something is due when it fires. The update itself has taken time, so the next step can already be due.
        TimeSpan delay = TimeSpan.FromMilliseconds(Math.Max(0, Math.Ceiling((next.Value - Now).TotalMilliseconds)));
        _timer.Change(delay < s_maxDelay ? delay : s_maxDelay, Timeout.InfiniteTimeSpan);
    }
}
