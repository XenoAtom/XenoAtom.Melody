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

    // The network needs about a second to accept a name. Without a card, it never does.
    private static readonly TimeSpan s_maxAnnouncement = TimeSpan.FromSeconds(5);

    // XenoAtom.Mdns announces a name separately with IPv4 and with IPv6 on each card, and tells only of the first of these announcements. The others came at most 0.23 s later in a virtual machine. RFC 6762
    // lets a machine wait a second longer when two of them ask for the same name at once. A member of the library that tells of all announcements would replace this pause.
    private static readonly TimeSpan s_otherAnnouncements = TimeSpan.FromSeconds(2);

    private readonly MdnsNetwork _cards = new();
    private readonly MdnsResponder _responder;
    private readonly Logger _log;
    private readonly int _port;
    private readonly MdnsTextEntry[] _text;

    // The responder calls on a thread of its own. The lock is for what follows.
    private readonly Lock _gate = new();
    private MdnsAnnouncement _announcement;
    private string? _name, _problem;

    /// <summary>Begins to answer on the cards of <see cref="FollowNetworkAsync"/>.</summary>
    /// <param name="name">The name of the machine.</param>
    /// <param name="pairing">The key of the machine.</param>
    /// <param name="port">The port of the server.</param>
    /// <param name="version">The version of Melody.</param>
    /// <param name="log">The log of the service.</param>
    internal MachineAnnouncer(string name, PairingFile pairing, int port, string version, Logger log)
    {
        _log = log;
        _port = port;
        string key = pairing.GetMachineKeyHash();
        _text = [new(MachineAnnouncement.KeyEntry, key), new(MachineAnnouncement.VersionEntry, version)];
        _responder = new MdnsResponder(new MdnsResponderOptions { HostName = PairingFile.GetHostName(key).Split('.')[0], Network = _cards });
        _announcement = Add(name);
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

    /// <summary>Announces the machine with another name. Its PC finds it by its key, which stays, and by the name of its host, which is made of the key. Nobody may call this twice at the same time.</summary>
    /// <param name="name">The new name.</param>
    /// <param name="stopping">Ends the wait for the network.</param>
    internal async Task RenameAsync(string name, CancellationToken stopping)
    {
        MdnsAnnouncement old, added;
        lock (_gate)
        {
            if (_announcement.Service.Name == Cut(name)) return;
            old = _announcement;
            _announcement = added = Add(name);
        }

        // Keep a visible name until the new one is announced everywhere. With no card there is nothing to withdraw, so do not delay the next name.
        if (old.IsAnnounced)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            limit.CancelAfter(s_maxAnnouncement);
            await WaitUntilAnnouncedEverywhereAsync(added, limit.Token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }
        await old.DisposeAsync();

        static async Task WaitUntilAnnouncedEverywhereAsync(MdnsAnnouncement announcement, CancellationToken cancellationToken)
        {
            await announcement.WaitUntilAnnouncedAsync(cancellationToken);
            await Task.Delay(s_otherAnnouncements, cancellationToken);
        }
    }

    /// <summary>Says goodbye, so that the PC does not look for a machine that is off.</summary>
    public ValueTask DisposeAsync() => _responder.DisposeAsync();

    private MdnsAnnouncement Add(string name) => _responder.Add(new MdnsService(Cut(name), MachineAnnouncement.ServiceType, _port) { Text = _text });

    // The kernel allows 64 characters, but a name in the network has at most 63 bytes.
    private static string Cut(string name) => name[..Math.Min(name.Length, MaxAnnouncementNameLength)];

    /// <summary>It is never called twice at the same time.</summary>
    private void OnChanged()
    {
        MdnsAnnouncement announcement;
        lock (_gate) announcement = _announcement;
        string wanted = announcement.Service.Name;
        if (_responder.Problem is var problem && problem != _problem)
        {
            _problem = problem;
            if (problem is not null) _log.Warn($"The machine cannot tell the network where it is: {problem}");
        }

        if (!announcement.IsAnnounced || announcement.Name == _name) return;
        _name = announcement.Name;
        _log.Info(_name == wanted ? $"The network knows this machine as {_name}." : $"Another machine in the network has the name {wanted}, so this one is called '{_name}' there. Its PC finds it all the same.");
    }
}
