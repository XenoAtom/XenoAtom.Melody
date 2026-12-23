// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>What the PC knows about a machine now.</summary>
/// <param name="Name">The name.</param>
/// <param name="Type"><c>VM</c> or <c>Machine</c>.</param>
/// <param name="Status"><c>Online</c>, <c>Offline</c> for a virtual machine that does not run, <c>NotReachable</c>, or <c>NotPaired</c> for one that was only seen in the network.</param>
/// <param name="Address">Its address and port.</param>
/// <param name="Problem">Why it cannot be reached, or <see langword="null"/>.</param>
/// <param name="Version">The version of Melody.</param>
/// <param name="Generation">The generation of System that runs.</param>
/// <param name="ClaimedBy">Who works with it, or <see langword="null"/>.</param>
/// <param name="ServicesNotWorking">The services that failed or wait, or <see langword="null"/> when it cannot be reached.</param>
public sealed record DeviceStatus(string Name, string Type, string Status, string Address, string? Problem, string? Version, string? Generation, string? ClaimedBy, ServiceStatus[]? ServicesNotWorking)
{
    /// <summary>Gets the two copies of its system, or <see langword="null"/> when nobody has asked for them or <see cref="SystemProblem"/> tells why they are not known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SystemVersions? System { get; init; }

    /// <summary>Gets why the copies of its system are not known, or <see langword="null"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SystemProblem { get; init; }

    /// <summary>Gets whether it answers.</summary>
    [JsonIgnore]
    public bool IsOnline => Status == OnlineStatus;

    /// <summary>Gets whether this PC knows its key. Without it, the machine was only seen in the network, and nothing proves what it says.</summary>
    [JsonIgnore]
    public bool IsPaired => Status != NotPairedStatus;

    internal const string OnlineStatus = "Online", OfflineStatus = "Offline", NotReachableStatus = "NotReachable", NotPairedStatus = "NotPaired";
}

public sealed partial class MelodyDevice
{
    /// <summary>The component of System in the log.</summary>
    private const string SystemComponent = "melody.system";

    /// <summary>How many machines that this PC does not know are shown. Everybody in the network can invent some.</summary>
    private const int MaxFound = 50;

    private static readonly TimeSpan s_timeToFind = TimeSpan.FromSeconds(2);

    /// <summary>Asks all machines that this PC knows, at the same time.</summary>
    /// <param name="store">The machines.</param>
    /// <param name="key">The key of this PC.</param>
    /// <param name="timeout">How long to wait for each one.</param>
    /// <param name="cancellationToken">Cancels it.</param>
    /// <returns>The machines, by their name.</returns>
    public static async Task<DeviceStatus[]> ListAsync(DeviceStore store, PcKey key, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        return await Task.WhenAll(store.List().Select(async known =>
        {
            await using var device = new MelodyDevice(known, key, new MelodyDeviceOptions { Deadline = timeout, Store = store });
            return await device.GetStatusAsync(cancellationToken).ConfigureAwait(false);
        })).ConfigureAwait(false);
    }

    /// <summary>Asks all machines that this PC knows, and looks for others in its network at the same time.</summary>
    /// <param name="store">The machines that this PC knows.</param>
    /// <param name="key">The key of this PC.</param>
    /// <param name="timeout">How long to wait for each one.</param>
    /// <param name="cancellationToken">Cancels it.</param>
    /// <returns>The known machines by their name, then the others. What the others say about themselves is not proven.</returns>
    public static async Task<DeviceStatus[]> ListAllAsync(DeviceStore store, PcKey key, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        Task<FoundDevice[]> search = DeviceFinder.Default.FindAsync(s_timeToFind, cancellationToken);
        DeviceStatus[] known = await ListAsync(store, key, timeout, cancellationToken).ConfigureAwait(false);
        HashSet<string> keys = [.. store.List().Select(static device => device.MachineKey)];
        return
        [
            .. known,
            .. (await search.ConfigureAwait(false)).Where(device => keys.Add(device.Key)).Take(MaxFound).Select(static device => new DeviceStatus(device.Name, "Machine", DeviceStatus.NotPairedStatus, $"{device.EndPoints[0]}",
                $"{device.Name} is in the network, and not paired with this PC.", device.Version, null, null, null)),
        ];
    }

    /// <summary>Tells whether the machine answers, and what does not work on it.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The status. A machine that does not answer has one too.</returns>
    public async Task<DeviceStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        string type = Device.Vm is null ? "Machine" : "VM";
        if (!Device.IsPossible) return new DeviceStatus(Name, type, DeviceStatus.OfflineStatus, GetAddress(), null, null, null, null, null);
        try
        {
            DeviceInfo info = await Open<IDevlink>().GetDeviceAsync(cancellationToken).ConfigureAwait(false);
            ServiceStatus[] services = await Open<IServices>().ListAsync(cancellationToken).ConfigureAwait(false);
            return new DeviceStatus(Name, type, DeviceStatus.OnlineStatus, GetAddress(), null, info.Version, info.Generation, info.Claim?.Owner,
                [.. services.Where(static service => service.State is ServiceState.Waiting or ServiceState.Backoff or ServiceState.Failed)]);
        }
        catch (JsonRpcException exception)
        {
            return new DeviceStatus(Name, type, DeviceStatus.NotReachableStatus, GetAddress(), Explain(exception).Message, null, null, null, null);
        }

        string GetAddress()
        {
            KnownDevice device = Device;
            return $"{device.Address}:{device.Port}";
        }
    }

    /// <summary>Tells the same as <see cref="GetStatusAsync"/>, and what is in the two copies of the system.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The status. When the machine answers and does not know its copies, <see cref="DeviceStatus.SystemProblem"/> tells why.</returns>
    public async Task<DeviceStatus> GetFullStatusAsync(CancellationToken cancellationToken = default)
    {
        DeviceStatus status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
        if (!status.IsOnline) return status;
        try
        {
            return status with { System = await GetSystemAsync(cancellationToken).ConfigureAwait(false) };
        }
        catch (Exception exception) when (exception is MelodyDeviceException or JsonRpcException)
        {
            return status with { SystemProblem = exception.Message };
        }
    }
}
