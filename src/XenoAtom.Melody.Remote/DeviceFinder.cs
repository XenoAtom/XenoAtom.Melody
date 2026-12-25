// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using XenoAtom.Mdns;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Remote;

/// <summary>A machine that says in the local network that it runs Melody. Everybody can say that: only a connection proves the key.</summary>
/// <param name="Name">Its name, with a number behind it when another machine has the same one, such as <c>lab-pc (2)</c>. It has no other characters than these.</param>
/// <param name="Key">The <see cref="PublicKeyHash"/> that it says to have.</param>
/// <param name="Version">The version of Melody, or <see langword="null"/> when it says none that is possible.</param>
/// <param name="EndPoints">Where it can be reached, at least one.</param>
public sealed record FoundDevice(string Name, string Key, string? Version, IReadOnlyList<IPEndPoint> EndPoints);

/// <summary>
/// Finds machines in the local network, with mDNS. It needs no service and no open port on this PC.
/// </summary>
/// <remarks>What comes from the network was written by strangers. So everything that no machine of Melody says is left out here, and the rest proves nothing.</remarks>
public sealed class DeviceFinder
{
    private const int MaxVersionLength = 64;

    private readonly Func<CancellationToken, IAsyncEnumerable<FoundDevice[]>> _watch;

    /// <summary>Creates a finder with the network cards of this PC.</summary>
    public DeviceFinder() : this(WatchNetworkAsync)
    {
    }

    /// <summary>Creates a finder for a test.</summary>
    /// <param name="watch">Gives all machines each time.</param>
    internal DeviceFinder(Func<CancellationToken, IAsyncEnumerable<FoundDevice[]>> watch) => _watch = watch;

    /// <summary>Gets the finder of everything that names no other one. The tests have one that does not use the network.</summary>
    internal static DeviceFinder Default { get; set; } = new();

    /// <summary>Gives the machines that say something in this time.</summary>
    /// <param name="duration">How long it waits. One or two seconds are enough in most networks.</param>
    /// <param name="cancellationToken">Ends the search.</param>
    /// <returns>The machines, by their name. One that several network cards see is there once. The list is empty when the network cannot be used.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The duration is not positive.</exception>
    /// <exception cref="OperationCanceledException">The search was cancelled.</exception>
    public async Task<FoundDevice[]> FindAsync(TimeSpan duration, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        time.CancelAfter(duration);
        FoundDevice[] found = [];
        try
        {
            await foreach (FoundDevice[] devices in WatchAsync(time.Token).ConfigureAwait(false)) found = devices;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // The time is over.
        }
        return found;
    }

    /// <summary>Gives all machines each time one comes, goes or changes. It ends when the network cannot be used.</summary>
    internal IAsyncEnumerable<FoundDevice[]> WatchAsync(CancellationToken cancellationToken) => _watch(cancellationToken);

    private static async IAsyncEnumerable<FoundDevice[]> WatchNetworkAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using IAsyncEnumerator<MdnsInstance[]> instances = new MdnsBrowser().WatchAsync(MachineAnnouncement.ServiceType, cancellationToken).GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await instances.MoveNextAsync().ConfigureAwait(false)) yield break;
            }
            catch (SocketException)
            {
                yield break; // No network card can be used. The last known address can still be right.
            }
            yield return [.. instances.Current.Select(Read).OfType<FoundDevice>()];
        }
    }

    /// <summary>Reads what a machine of Melody says.</summary>
    /// <returns>The machine, or <see langword="null"/> when no machine says such a thing.</returns>
    internal static FoundDevice? Read(MdnsInstance instance)
    {
        string? key = instance.GetText(MachineAnnouncement.KeyEntry);
        if (key is null || !PublicKeyHash.IsValid(key) || !IsPossibleName(instance.Name) || instance.Port is <= 0 or > IPEndPoint.MaxPort) return null;
        IPEndPoint[] endPoints = [.. instance.Addresses.Where(IsPossibleAddress).Select(address => new IPEndPoint(address, instance.Port)).Distinct()];
        if (endPoints.Length == 0) return null;
        string? version = instance.GetText(MachineAnnouncement.VersionEntry);
        return new FoundDevice(instance.Name, key, version is { Length: > 0 and <= MaxVersionLength } && version.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '+') ? version : null, endPoints);
    }

    /// <summary>The library puts a number behind the name of the second machine with the same one.</summary>
    private static bool IsPossibleName(string name)
    {
        int end = name.IndexOf(' ');
        if (end < 0) return IsMachineName(name);
        ReadOnlySpan<char> number = name.AsSpan(end + 1);
        if (number.Length is <= 2 or > 8 || number[0] != '(' || number[^1] != ')' || number[1..^1].ContainsAnyExceptInRange('0', '9')) return false;

        // A conflict suffix can shorten an ASCII name to fit the 63-byte label, leaving a hyphen at the cut.
        string prefix = name[..end];
        return IsMachineName(prefix) || (name.Length == 63 && prefix.EndsWith('-') && IsMachineName(prefix.TrimEnd('-')));
    }

    /// <summary>A machine announces the name in its settings, or the one from its pairing. Each of the two allows some names that the other one does not. Both have only small letters.</summary>
    private static bool IsMachineName(string name) => PairingFile.IsValidName(name) || (BootConfig.IsMachineName(name) && !name.AsSpan().ContainsAnyInRange('A', 'Z'));

    /// <summary>A machine is another computer. So nobody can send this PC to one of its own programs, or to a whole network.</summary>
    private static bool IsPossibleAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return !IPAddress.IsLoopback(address) && !address.IsIPv6Multicast && !address.Equals(IPAddress.IPv6Any)
            && (address.AddressFamily != AddressFamily.InterNetwork || address.GetAddressBytes()[0] is > 0 and < 224);
    }
}
