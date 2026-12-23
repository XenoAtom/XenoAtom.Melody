// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.NetworkInformation;

namespace XenoAtom.Melody.NetworkService;

/// <summary>Where a <see cref="DhcpClient"/> is.</summary>
internal enum DhcpState
{
    /// <summary>The card has no cable, so there is nobody to ask.</summary>
    NoCable,

    /// <summary>It looks for an address.</summary>
    Asking,

    /// <summary>It has an address that can be used.</summary>
    Online,
}

/// <summary>A message that a <see cref="DhcpClient"/> wants to send.</summary>
/// <param name="Message">The message.</param>
/// <param name="Destination">One server, or <see cref="IPv4.Broadcast"/>.</param>
internal readonly record struct DhcpSend(DhcpMessage Message, IPv4 Destination);

/// <summary>
/// Gets an address for one card (RFC 2131). It has no socket and no timer: the owner sends what <see cref="Step"/> returns, passes on what arrives, and calls <see cref="Step"/> again at
/// <see cref="NextStep"/>. All times are of a clock that only runs forward, never the time of day, which can be wrong until the network is there.
/// </summary>
/// <param name="card">The hardware address of the card.</param>
/// <param name="hostName">The name of this machine, for the list of the router, or <see langword="null"/>.</param>
/// <param name="createTransactionId">Creates the random numbers with which the answers are recognized.</param>
internal sealed class DhcpClient(PhysicalAddress card, string? hostName, Func<uint> createTransactionId)
{
    private static readonly TimeSpan s_firstRetry = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_lastRetry = TimeSpan.FromSeconds(30);

    // While a lease gets old. Half of the time that is left, but not less.
    private static readonly TimeSpan s_minRenewalRetry = TimeSpan.FromSeconds(10);

    // After 1, 2 and 4 seconds, a server that was asked for something of its own does not answer anymore.
    private const int MaxRequests = 3;

    private const string NoAnswer = "No DHCP server answers.";

    private enum Phase
    {
        None,

        /// <summary>Asks whether an address that it had is still right.</summary>
        Confirming,

        /// <summary>Asks who has an address.</summary>
        Discovering,

        /// <summary>Has chosen an offer, and asks the server for it.</summary>
        Requesting,

        /// <summary>Has an address, and nothing to do.</summary>
        Bound,

        /// <summary>Asks its server for more time.</summary>
        Renewing,

        /// <summary>Asks all servers for more time.</summary>
        Rebinding,
    }

    private Phase _phase;
    private int _sent;               // Messages in this phase
    private int _discovered;         // Questions to everybody since the last address
    private uint _transactionId;
    private TimeSpan _asked;         // When this transaction began
    private TimeSpan _next;
    private bool _isUsable;          // Whether Lease was right after the cable came back
    private bool _mayHaveMoved;      // Whether the cable can now lead to another network
    private IPv4? _remembered;
    private DhcpLease? _offer;
    private IPv4? _unreliable;       // The server that has not kept its last offer
    private DhcpLease? _lastResort;  // Its next offer, for the case that no other server has one
    private TimeSpan _lastDiscover;

    // Of Lease
    private TimeSpan _renewal;
    private TimeSpan _rebinding;
    private TimeSpan _end;

    /// <summary>Gets where the client is.</summary>
    public DhcpState State => _phase == Phase.None ? DhcpState.NoCable : Lease is not null && _isUsable ? DhcpState.Online : DhcpState.Asking;

    /// <summary>Gets the address and all that came with it. It stays without a cable, until its time is over.</summary>
    public DhcpLease? Lease { get; private set; }

    /// <summary>Gets a number that is another one after each confirmation of a server, also when it changes nothing except the time.</summary>
    public int Confirmations { get; private set; }

    /// <summary>Gets whether a server has confirmed the lease since the start of the client.</summary>
    public bool IsConfirmed => Confirmations > 0;

    /// <summary>Gets why there is no address, for a person, or <see langword="null"/>.</summary>
    public string? Problem { get; private set; }

    /// <summary>Gets when <see cref="Step"/> has something to do, or <see langword="null"/> when only the cable changes something.</summary>
    public TimeSpan? NextStep
    {
        get
        {
            TimeSpan next = _phase == Phase.None ? TimeSpan.MaxValue : _next;
            if (Lease is not null && _end < next) next = _end;
            return next == TimeSpan.MaxValue ? null : next;
        }
    }

    /// <summary>Gets for how many seconds the lease can still be used, or <see cref="DhcpLease.Forever"/>.</summary>
    public uint GetRemainingSeconds(TimeSpan now) => _end == TimeSpan.MaxValue ? DhcpLease.Forever : (uint)Math.Clamp(Math.Ceiling((_end - now).TotalSeconds), 0, DhcpLease.Forever - 1);

    /// <summary>Asks for this address first, because the card had it before.</summary>
    public void Remember(IPv4 address) => _remembered = address;

    /// <summary>Takes over an address that the card already has. It is used at once, and a server is asked whether it is right.</summary>
    /// <param name="lease">The address. Its <see cref="DhcpLease.Seconds"/> are those that are left.</param>
    /// <param name="now">The time.</param>
    public void Adopt(DhcpLease lease, TimeSpan now)
    {
        Use(lease, now);
        _isUsable = true;
        _mayHaveMoved = false;
        Begin(Phase.Confirming, now);
    }

    /// <summary>The card has a cable: for the first time, or again, and then it can lead to another network.</summary>
    public void Connect(TimeSpan now)
    {
        _discovered = 0;
        _mayHaveMoved = Lease is not null;
        Begin(Lease is not null || _remembered is not null ? Phase.Confirming : Phase.Discovering, now);
    }

    /// <summary>The card has had no cable for so long that this is not only a bad contact.</summary>
    public void Disconnect()
    {
        _phase = Phase.None;
        _isUsable = false;
        Problem = null;
    }

    /// <summary>Does what is due.</summary>
    /// <returns>A message to send, or <see langword="null"/> when nothing is left to do until <see cref="NextStep"/>.</returns>
    public DhcpSend? Step(TimeSpan now)
    {
        if (Lease is not null && now >= _end)
        {
            Lease = null;
            if (_phase != Phase.None) Begin(Phase.Discovering, now);
        }

        while (_phase != Phase.None && now >= _next)
        {
            if (Act(now) is { } send) return send;
        }

        return null;
    }

    /// <summary>Takes a message that has arrived. One that is not an answer to the last question changes nothing.</summary>
    /// <returns>Whether something has changed.</returns>
    public bool Receive(DhcpMessage answer, TimeSpan now)
    {
        if (_sent == 0 || !answer.IsFromServer || answer.TransactionId != _transactionId || !answer.HardwareAddress.Equals(card)) return false;

        switch (answer.Type, _phase)
        {
            case (DhcpMessageType.Offer, Phase.Discovering):
                if (!DhcpLease.TryCreate(answer, out DhcpLease? offer, out string? problem)) return Refuse(problem);

                // A server that offers quickly and then does nothing must not keep the others from the card. They have one second.
                if (offer.Server == _unreliable && now - _lastDiscover < s_firstRetry)
                {
                    if (_lastResort is not null) return false;
                    _lastResort = offer;
                    _next = _lastDiscover + s_firstRetry;
                    return true;
                }

                _offer = offer;
                Begin(Phase.Requesting, now, isSameTransaction: true);
                return true;

            case (DhcpMessageType.Ack, Phase.Confirming or Phase.Requesting or Phase.Renewing or Phase.Rebinding):
                if (!IsFromChosenServer(answer)) return false;
                if (!DhcpLease.TryCreate(answer, out DhcpLease? lease, out problem)) return Refuse(problem);
                if (lease.Address != AskedAddress) return Refuse($"The DHCP server {lease.Server} confirms another address than the one that it was asked for.");
                Use(lease, _asked);
                _isUsable = true;
                _mayHaveMoved = false;
                _remembered = lease.Address;
                _unreliable = null;
                _discovered = 0;
                Confirmations++;
                Problem = null;
                _phase = Phase.Bound;
                _next = _renewal;
                return true;

            case (DhcpMessageType.Nak, Phase.Requesting):
                if (!IsFromChosenServer(answer)) return false;

                // It has offered the address and now refuses it. Without the delay, this could go on at full speed.
                TimeSpan delay = GetDelay(_discovered);
                _unreliable = _offer!.Server;
                Begin(Phase.Discovering, now);
                _next = now + delay;
                return true;

            case (DhcpMessageType.Nak, Phase.Confirming or Phase.Renewing or Phase.Rebinding):
                Lease = null;
                _remembered = null;
                Begin(Phase.Discovering, now);
                return true;

            default:
                return false;
        }
    }

    // While it asks everybody, the address can be a different one. In all other phases, it is known.
    private IPv4? AskedAddress => _phase == Phase.Requesting ? _offer!.Address : Lease?.Address ?? _remembered;

    private static TimeSpan GetDelay(int sent) => sent >= 5 ? s_lastRetry : s_firstRetry * (1 << sent);

    private bool IsFromChosenServer(DhcpMessage answer) => _phase != Phase.Requesting || (answer.TryGetAddress(DhcpOption.Server, out IPv4 server) && server == _offer!.Server);

    private bool Refuse(string problem)
    {
        // The first one stays. Otherwise a stranger could fill the log with many different ones.
        if (Problem is not null and not NoAnswer) return false;
        Problem = problem;
        return true;
    }

    private void Use(DhcpLease lease, TimeSpan start)
    {
        Lease = lease;
        bool isForever = lease.Seconds == DhcpLease.Forever;
        _end = isForever ? TimeSpan.MaxValue : start + TimeSpan.FromSeconds(lease.Seconds);
        _renewal = isForever ? TimeSpan.MaxValue : start + TimeSpan.FromSeconds(lease.RenewalSeconds);
        _rebinding = isForever ? TimeSpan.MaxValue : start + TimeSpan.FromSeconds(lease.RebindingSeconds);
    }

    private void Begin(Phase phase, TimeSpan now, bool isSameTransaction = false)
    {
        _phase = phase;
        _sent = 0;
        _next = now;
        _lastResort = null;
        if (!isSameTransaction) _transactionId = createTransactionId();
        _asked = now;
    }

    private DhcpSend? Act(TimeSpan now)
    {
        switch (_phase)
        {
            // An address that the card does not have yet is worth only one question.
            case Phase.Confirming when _sent >= (Lease is null ? 1 : MaxRequests):
                if (Lease is null || _mayHaveMoved)
                {
                    // Nobody says that the address is wrong. But when the cable leads to another network, a server there may not know that it should.
                    _isUsable = Lease is not null;
                    Begin(Phase.Discovering, now);
                }
                else
                {
                    _phase = Phase.Bound;
                    _next = _renewal;
                }
                return null;

            case Phase.Requesting when _sent >= MaxRequests:
                _unreliable = _offer!.Server;
                Begin(Phase.Discovering, now);
                return null;

            case Phase.Confirming:
            case Phase.Requesting:
                _next = now + GetDelay(_sent);
                DhcpMessage request = Create(DhcpMessageType.Request, now).With(DhcpOption.RequestedAddress, AskedAddress!.Value);
                if (_phase == Phase.Requesting) request.With(DhcpOption.Server, _offer!.Server!.Value);
                return Send(request, IPv4.Broadcast);

            case Phase.Discovering when _lastResort is not null:
                _offer = _lastResort;
                Begin(Phase.Requesting, now, isSameTransaction: true);
                return null;

            case Phase.Discovering:
                _next = now + GetDelay(_discovered);
                _lastDiscover = now;
                if (_discovered >= MaxRequests) Problem ??= NoAnswer;
                _discovered++;
                DhcpMessage discover = Create(DhcpMessageType.Discover, now);
                if ((Lease?.Address ?? _remembered) is { } wanted) discover.With(DhcpOption.RequestedAddress, wanted);
                return Send(discover, IPv4.Broadcast);

            case Phase.Bound:
                Begin(Lease!.Server is null ? Phase.Rebinding : Phase.Renewing, now);
                return null;

            case Phase.Renewing when now >= _rebinding:
                Begin(Phase.Rebinding, now);
                return null;

            // Each question has its own number here, because hours can be between them.
            case Phase.Renewing:
                Begin(Phase.Renewing, now);
                _next = GetRenewalRetry(now, _rebinding);
                return Send(Create(DhcpMessageType.Request, now), Lease!.Server!.Value);

            default:
                Begin(Phase.Rebinding, now);
                _next = GetRenewalRetry(now, _end);
                return Send(Create(DhcpMessageType.Request, now), IPv4.Broadcast);
        }
    }

    private static TimeSpan GetRenewalRetry(TimeSpan now, TimeSpan end)
    {
        TimeSpan half = (end - now) / 2;
        TimeSpan next = now + (half > s_minRenewalRetry ? half : s_minRenewalRetry);
        return next < end ? next : end;
    }

    private DhcpSend Send(DhcpMessage message, IPv4 destination)
    {
        _sent++;
        return new DhcpSend(message, destination);
    }

    private DhcpMessage Create(DhcpMessageType type, TimeSpan now)
    {
        // Only a client that asks for more time names its address here. It can receive an answer to this address.
        bool hasAddress = _phase is Phase.Renewing or Phase.Rebinding;
        var message = new DhcpMessage
        {
            Type = type,
            TransactionId = _transactionId,
            Seconds = (ushort)Math.Min((now - _asked).TotalSeconds, ushort.MaxValue),
            IsBroadcast = !hasAddress,
            ClientAddress = hasAddress ? Lease!.Address : default,
            HardwareAddress = card,
        };
        message.With(DhcpOption.RequestedOptions,
        [
            (byte)DhcpOption.SubnetMask, (byte)DhcpOption.Router, (byte)DhcpOption.DnsServers, (byte)DhcpOption.Mtu, (byte)DhcpOption.TimeServers,
            (byte)DhcpOption.LeaseTime, (byte)DhcpOption.Server, (byte)DhcpOption.RenewalTime, (byte)DhcpOption.RebindingTime,
        ]);
        message.With(DhcpOption.MaxMessageLength, [DhcpMessage.MaxLength >> 8, DhcpMessage.MaxLength & 0xFF]);
        if (hostName is not null) message.With(DhcpOption.HostName, System.Text.Encoding.ASCII.GetBytes(hostName));
        return message;
    }
}
