// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Mdns;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// Tells the local network where the machine is, so that its PC finds it without knowing its address: its name, its addresses, the port, the version of Melody, and the hash of its public key. Everybody in
/// the network can read that, and what they send is only a question.
/// </summary>
internal sealed class MachineAnnouncer : IAsyncDisposable
{
    private const int MaxAnnouncementNameLength = 63;

    private static readonly TimeSpan s_firstRetry = TimeSpan.FromMilliseconds(250), s_lastRetry = TimeSpan.FromSeconds(30);

    private readonly MdnsNetwork _cards = new();
    private readonly MdnsResponder _responder;
    private readonly MdnsAnnouncement _announcement;
    private readonly Logger _log;
    private readonly string _wantedName;
    private string? _name, _problem;

    /// <summary>Begins to answer on the cards of <see cref="FollowNetworkAsync"/>.</summary>
    /// <param name="pairing">The name and the key of the machine.</param>
    /// <param name="port">The port of the server.</param>
    /// <param name="version">The version of Melody.</param>
    /// <param name="log">The log of the service.</param>
    internal MachineAnnouncer(PairingFile pairing, int port, string version, Logger log)
    {
        _log = log;
        // Pairing names are ASCII and may have 64 characters, but an mDNS label has at most 63 bytes.
        _wantedName = pairing.Name[..Math.Min(pairing.Name.Length, MaxAnnouncementNameLength)];
        string key = pairing.GetMachineKeyHash();
        _responder = new MdnsResponder(new MdnsResponderOptions { HostName = PairingFile.GetHostName(key).Split('.')[0], Network = _cards });
        _announcement = _responder.Add(new MdnsService(_wantedName, MachineAnnouncement.ServiceType, port) { Text = [new(MachineAnnouncement.KeyEntry, key), new(MachineAnnouncement.VersionEntry, version)] });
        _responder.Changed += (_, _) => OnChanged();
        _responder.Start();
    }

    /// <summary>Uses the cards that have a cable, as long as the service runs. When <c>melody.network</c> has a problem, the last known cards count until it is back.</summary>
    internal async Task FollowNetworkAsync(INetwork network, TimeProvider time, CancellationToken stopping)
    {
        TimeSpan retry = s_firstRetry;
        while (true)
        {
            try
            {
                await foreach (NetworkState state in network.WatchStateAsync(stopping))
                {
                    retry = s_firstRetry;
                    _cards.Update(state.Cards.Where(static card => card.HasCable && card.Addresses.Length > 0).Select(static card => new MdnsNetworkCard(card.Name, card.Addresses)));
                }
            }
            catch (JsonRpcException exception)
            {
                _log.Debug($"The network cards are not known, so no new one is used: {exception.Message}");
            }
            await Task.Delay(retry, time, stopping);
            retry = retry * 2 < s_lastRetry ? retry * 2 : s_lastRetry;
        }
    }

    /// <summary>Says goodbye, so that the PC does not look for a machine that is off.</summary>
    public ValueTask DisposeAsync() => _responder.DisposeAsync();

    /// <summary>It is never called twice at the same time.</summary>
    private void OnChanged()
    {
        if (_responder.Problem is var problem && problem != _problem)
        {
            _problem = problem;
            if (problem is not null) _log.Warn($"The machine cannot tell the network where it is: {problem}");
        }

        if (!_announcement.IsAnnounced || _announcement.Name == _name) return;
        _name = _announcement.Name;
        _log.Info(_name == _wantedName ? $"The network knows this machine as {_name}." : $"Another machine in the network has the name {_wantedName}, so this one is called '{_name}' there. Its PC finds it all the same.");
    }
}
