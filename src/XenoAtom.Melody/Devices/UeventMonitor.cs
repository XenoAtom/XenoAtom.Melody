// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using XenoAtom.Linux;
using XenoAtom.Linux.Net;

namespace XenoAtom.Melody.Devices;

/// <summary>
/// Reconciled device entry tracked by <see cref="UeventMonitor"/> from sysfs coldplug enumeration
/// and live <c>NETLINK_KOBJECT_UEVENT</c> hotplug notifications.
/// </summary>
/// <param name="DevPath">Kernel sysfs device path (<c>DEVPATH</c>).</param>
/// <param name="Subsystem">Kernel subsystem (<c>drm</c>, <c>input</c>, <c>block</c>, etc.).</param>
/// <param name="DevName">Optional device node relative to <c>/dev</c> (<c>DEVNAME</c>).</param>
/// <param name="Major">Optional device major number.</param>
/// <param name="Minor">Optional device minor number.</param>
/// <param name="LastSeqNum">Highest uevent sequence number applied to this entry (0 for coldplug-only entries).</param>
/// <param name="Modalias">Optional kernel hardware modalias (<c>MODALIAS</c>) associated with this device.</param>
public sealed record DeviceNodeInfo(
    string DevPath,
    string Subsystem,
    string? DevName,
    int? Major,
    int? Minor,
    ulong LastSeqNum,
    string? Modalias = null)
{
    /// <summary>Gets the full <c>/dev/...</c> device node path when <see cref="DevName"/> is present.</summary>
    public string? FullDevicePath => string.IsNullOrEmpty(DevName) || DevName.StartsWith('/') ||
        DevName.Contains('\\') || DevName.Contains('\0') ||
        DevName.Split('/').Any(static part => part.Length == 0 || part is "." or "..")
        ? null : "/dev/" + DevName;
}

/// <summary>
/// Kind of hotplug inventory change raised by <see cref="UeventMonitor"/>.
/// </summary>
public enum DeviceChangeKind
{
    /// <summary>A new device appeared.</summary>
    Added = 0,

    /// <summary>An existing device changed properties or state.</summary>
    Changed = 1,

    /// <summary>A previously tracked device was removed.</summary>
    Removed = 2,
}

/// <summary>
/// Event payload emitted when <see cref="UeventMonitor"/> reconciles a device change.
/// </summary>
/// <param name="Kind">Whether the device was added, changed, or removed.</param>
/// <param name="Device">The reconciled <see cref="DeviceNodeInfo"/>.</param>
public sealed record DeviceChangeEvent(DeviceChangeKind Kind, DeviceNodeInfo Device);

/// <summary>
/// What <see cref="UeventMonitor.ApplyColdplugSnapshot"/> changed in the device inventory.
/// </summary>
/// <param name="Added">Number of devices that appeared. A device that replaced another at the same path counts here and in <paramref name="Removed"/>.</param>
/// <param name="Changed">Number of devices whose properties changed or whose node name was also held by a removed device.</param>
/// <param name="Removed">Number of devices that went away.</param>
public readonly record struct DeviceInventoryChanges(int Added, int Changed, int Removed);

/// <summary>
/// Subscribes to <c>NETLINK_KOBJECT_UEVENT</c> before enumerating <c>sysfs</c> and reconciles
/// coldplug and hotplug device events. The inventory holds what the kernel said in its messages;
/// when some were lost, <see cref="EventsLost"/> asks to read it again from sysfs.
/// </summary>
/// <remarks>
/// One caller at a time may poll and enumerate: a sysfs snapshot that is applied after later messages would bring back
/// what these removed.
/// </remarks>
public sealed class UeventMonitor : IDisposable
{
    /// <summary>Kernel uevent multicast group (<c>1u</c>).</summary>
    public const uint KernelUeventGroup = 1u;

    /// <summary>
    /// The kernel doubles the requested limit to 16 MiB. Only queued messages consume memory.
    /// </summary>
    private const int ReceiveBufferBytes = 8 * 1024 * 1024;

    /// <summary>Larger than a kernel message: 2 KiB of variables (<c>UEVENT_BUFFER_SIZE</c>), after an action and a path that are also in them.</summary>
    private const int MaxMessageBytes = 8192;

    /// <summary>
    /// Bounds work during a flood. Allow enough receives to drain a typical full queue in one poll.
    /// </summary>
    internal const int MaxMessagesPerPoll = 2 * ReceiveBufferBytes / 512;

    /// <summary>Minimum time between two <see cref="EventsLost"/>, so a steady flood of messages does not turn into a steady scan of sysfs.</summary>
    internal static readonly TimeSpan MinLossInterval = TimeSpan.FromSeconds(1);

    private readonly object _lock = new();
    private readonly TimeProvider _timeProvider;
    private MessageReceiver? _receive;
    private LinuxError? _pendingLoss;
    private long _pendingLossTimestamp;
    private long? _lastLossTimestamp;
    private readonly Dictionary<string, DeviceNodeInfo> _devices = new(StringComparer.Ordinal);
    private OwnedFd? _socketFd;
    private int _disposed;
    private readonly Dictionary<string, ulong> _lastSequences = new(StringComparer.Ordinal);

    /// <summary>Initializes a new <see cref="UeventMonitor"/>.</summary>
    public UeventMonitor()
    {
        _timeProvider = TimeProvider.System;
    }

    /// <summary>Initializes a subscribed monitor that reads from <paramref name="receive"/> instead of a socket, for tests.</summary>
    internal UeventMonitor(MessageReceiver receive, TimeProvider timeProvider)
    {
        _receive = receive;
        _timeProvider = timeProvider;
    }

    /// <summary>Why a drain stopped.</summary>
    private enum DrainEnd
    {
        /// <summary>The queue was read empty.</summary>
        Empty,

        /// <summary>The number of messages or the time of a poll was used up. The rest waits for the next poll.</summary>
        Limit,

        /// <summary>The socket failed.</summary>
        Error,
    }

    /// <summary>Reads one message without waiting, with the results of <see cref="NetlinkSocket.Receive"/>.</summary>
    internal delegate LinuxResult<int> MessageReceiver(Span<byte> buffer, out SockAddrNl sender);

    /// <summary>
    /// Raised whenever a device is added, changed, or removed during coldplug or hotplug reconciliation.
    /// </summary>
    public event Action<DeviceChangeEvent>? DeviceChanged;

    /// <summary>
    /// Raised for every valid non-stale kernel <see cref="UeventMessage"/> received via <see cref="ProcessUevent"/>
    /// (including bus-level <c>MODALIAS</c> events that do not carry a <c>DEVNAME</c>).
    /// </summary>
    public event Action<UeventMessage>? UeventReceived;

    /// <summary>
    /// Raised by <see cref="PollPendingEvents"/> after its drain, when messages of the kernel were lost: the inventory misses
    /// changes until it is read again with <see cref="EnumerateSysfsColdplug"/> or <see cref="ApplyColdplugSnapshot"/>.
    /// Several losses raise it once, with the first error, and at most once per second: a later loss waits for a next poll.
    /// </summary>
    public event Action<LinuxError>? EventsLost;

    /// <summary>Filters live messages by subsystem, or accepts all when <see langword="null"/>. Does not filter snapshots.</summary>
    public string? SubsystemFilter { get; init; }

    /// <summary>
    /// Gets the time after which a poll stops reading and leaves the other messages for the next one, or <see langword="null"/>
    /// for no limit in time. A poll handles at least one message. The handlers of <see cref="EventsLost"/> are not part of it.
    /// </summary>
    public TimeSpan? DrainTimeLimit { get; init; }

    /// <summary>Gets a value indicating whether the monitor currently holds an open Netlink uevent socket.</summary>
    public bool IsSubscribed => _socketFd is not null && !_socketFd.IsClosed;

    /// <summary>Gets whether <see cref="EventsLost"/> has to be raised by a next poll, which has to come even when no more messages do. Only between two polls.</summary>
    internal bool IsLossPending => _pendingLoss is not null;

    /// <summary>
    /// Opens and binds a non-blocking <c>NETLINK_KOBJECT_UEVENT</c> socket.
    /// Always call this BEFORE <see cref="EnumerateSysfsColdplug"/> to avoid missing hotplug events.
    /// </summary>
    public LinuxResult Subscribe()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_receive is not null)
        {
            return LinuxResult.Success;
        }

        var res = OpenSocket();
        if (res.IsError)
        {
            return res.Error;
        }

        Subscribe(res.Value!);
        return LinuxResult.Success;
    }

    /// <summary>Reads from a socket of <see cref="OpenSocket"/>. The monitor closes it.</summary>
    /// <exception cref="InvalidOperationException">The monitor already has a socket.</exception>
    internal void Subscribe(OwnedFd socket)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_receive is not null) throw new InvalidOperationException("The monitor already has a socket.");
        _socketFd = socket;
        _receive = ReceiveFromSocket;
    }

    /// <summary>
    /// Opens a socket that gets the event of each device from now on. Its queue is made larger when the process has <c>CAP_NET_ADMIN</c>.
    /// Without it the default size stays, which only makes a loss more likely.
    /// </summary>
    internal static LinuxResult<OwnedFd> OpenSocket()
    {
        LinuxResult<OwnedFd> socket = NetlinkSocket.Create(NetlinkProtocol.KObjectUevent, KernelUeventGroup, nonBlocking: true);
        if (socket.IsSuccess)
        {
            using FdLease lease = socket.Value!.Borrow();
            _ = NetlinkSocket.SetReceiveBufferSize(lease.Fd, ReceiveBufferBytes);
        }

        return socket;
    }

    /// <summary>
    /// Enumerates the devices of <c>/sys/class/&lt;subsystem&gt;</c> for <paramref name="subsystems"/>
    /// and reconciles them into the device inventory, as <see cref="ApplyColdplugSnapshot"/> does.
    /// </summary>
    /// <param name="subsystems">Subsystems to scan (for example <c>["input", "drm", "block"]</c>).</param>
    /// <param name="sysfsRoot">Sysfs mount root (defaults to <c>/sys</c>).</param>
    /// <returns>What changed in the inventory.</returns>
    public DeviceInventoryChanges EnumerateSysfsColdplug(IEnumerable<string> subsystems, string sysfsRoot = "/sys")
    {
        ArgumentNullException.ThrowIfNull(subsystems);
        var discovered = new List<DeviceNodeInfo>();
        var modaliases = new List<string>();
        foreach (string subsystem in subsystems)
        {
            SysfsDeviceScanner.ScanClass(subsystem, sysfsRoot, modaliases, discovered);
        }

        return ApplyColdplugSnapshot(discovered, sysfsRoot);
    }

    /// <summary>
    /// Reconciles devices just read from sysfs into the inventory, which then holds what sysfs says: devices of the snapshot
    /// are added or updated, and tracked devices that left sysfs are removed. Messages still queued are applied by the next
    /// <see cref="PollPendingEvents"/>.
    /// </summary>
    /// <remarks>
    /// Removals are raised first, because a new device can have the <c>/dev</c> name of one that went away. A device with
    /// another node than before at the same path is a removal and an addition. A surviving device that shares a
    /// removed node name is reported as changed even if its properties are identical.
    /// </remarks>
    /// <param name="snapshot">The devices read from sysfs. It may cover only some subsystems: other tracked devices are looked up in <paramref name="sysfsRoot"/>.</param>
    /// <param name="sysfsRoot">Sysfs mount root (defaults to <c>/sys</c>).</param>
    /// <returns>What changed in the inventory.</returns>
    public DeviceInventoryChanges ApplyColdplugSnapshot(IEnumerable<DeviceNodeInfo> snapshot, string sysfsRoot = "/sys")
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(sysfsRoot);
        var current = new Dictionary<string, DeviceNodeInfo>(StringComparer.Ordinal);
        foreach (DeviceNodeInfo device in snapshot)
        {
            // A device can be listed under its bus and under its class.
            if (!string.IsNullOrWhiteSpace(device.DevPath)) current.TryAdd(device.DevPath, device);
        }

        var events = new List<DeviceChangeEvent>();
        int added = 0;
        int removed = 0;
        lock (_lock)
        {
            foreach (DeviceNodeInfo tracked in _devices.Values)
            {
                bool gone = current.TryGetValue(tracked.DevPath, out DeviceNodeInfo? device)
                    ? HasOtherNode(tracked, device)
                    : !ExistsInSysfs(tracked, sysfsRoot);
                if (gone) events.Add(new DeviceChangeEvent(DeviceChangeKind.Removed, tracked));
            }

            removed = events.Count;
            HashSet<string>? removedNames = null;
            foreach (DeviceChangeEvent removal in events)
            {
                _devices.Remove(removal.Device.DevPath);
                if (removal.Device.DevName is { } name) (removedNames ??= new(StringComparer.Ordinal)).Add(name);
            }

            foreach (DeviceNodeInfo device in current.Values)
            {
                DeviceNodeInfo info = device;
                if (_devices.TryGetValue(device.DevPath, out DeviceNodeInfo? tracked))
                {
                    info = device with { LastSeqNum = tracked.LastSeqNum };
                    // A lost remove followed by a delivered add leaves both paths tracked. Removing the old
                    // path detaches the reader by name, so notify the surviving owner even if it is unchanged.
                    bool reused = info.DevName is { } name && removedNames?.Contains(name) == true;
                    if (info == tracked && !reused) continue;
                }
                else
                {
                    added++;
                }

                _devices[device.DevPath] = info;
                events.Add(new DeviceChangeEvent(tracked is null ? DeviceChangeKind.Added : DeviceChangeKind.Changed, info));
            }
        }

        foreach (DeviceChangeEvent ev in events)
        {
            DeviceChanged?.Invoke(ev);
        }

        return new DeviceInventoryChanges(added, events.Count - removed - added, removed);
    }

    private static bool HasOtherNode(DeviceNodeInfo tracked, DeviceNodeInfo device) =>
        tracked.DevName is not null &&
        (tracked.DevName != device.DevName || tracked.Major != device.Major || tracked.Minor != device.Minor);

    /// <summary>
    /// The kernel removes the <c>uevent</c> file of a device before it sends the <c>remove</c> message, and its directory after.
    /// Other objects, such as modules or network queues, may have no such file.
    /// </summary>
    private static bool ExistsInSysfs(DeviceNodeInfo device, string sysfsRoot)
    {
        string path = Path.Combine(sysfsRoot, device.DevPath.TrimStart('/'));
        return device.DevName is null ? Directory.Exists(path) : File.Exists(Path.Combine(path, "uevent"));
    }

    /// <summary>
    /// Drains the queued kernel uevents, at most a bounded number and within <see cref="DrainTimeLimit"/> so the caller goes
    /// on during a flood, then raises <see cref="EventsLost"/> when some were lost. When the queue is not empty yet, it waits
    /// for the polls that empty it, for at most a second.
    /// Ignores messages from nonzero Netlink ports.
    /// </summary>
    /// <returns>The number of kernel messages that updated the inventory.</returns>
    /// <exception cref="ObjectDisposedException">The monitor is disposed.</exception>
    public int PollPendingEvents()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_receive is null)
        {
            return 0;
        }

        bool wasPending = _pendingLoss is not null;
        int count = Drain(_receive, out DrainEnd end);

        // After an overrun the kernel drops every message until the queue was read empty, and does not say so again.
        // Only a snapshot read after that is complete, so the loss stays pending when the drain stopped before.
        if (_pendingLoss is { } loss)
        {
            if (!wasPending) _pendingLossTimestamp = _timeProvider.GetTimestamp();

            // The next polls can empty the queue, and one snapshot is then enough. A flood may never let them.
            bool ready = end != DrainEnd.Limit || _timeProvider.GetElapsedTime(_pendingLossTimestamp) >= MinLossInterval;
            if (ready && (_lastLossTimestamp is not { } last || _timeProvider.GetElapsedTime(last) >= MinLossInterval))
            {
                EventsLost?.Invoke(loss);
                _lastLossTimestamp = _timeProvider.GetTimestamp();
                if (end == DrainEnd.Empty) _pendingLoss = null;
            }
        }

        return count;
    }

    private int Drain(MessageReceiver receive, out DrainEnd end)
    {
        end = DrainEnd.Limit;
        long start = _timeProvider.GetTimestamp();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxMessageBytes);
        int count = 0;
        try
        {
            for (int received = 0; received < MaxMessagesPerPoll; received++)
            {
                if (received > 0 && DrainTimeLimit is { } limit && _timeProvider.GetElapsedTime(start) >= limit)
                {
                    break;
                }

                LinuxResult<int> res = receive(buffer.AsSpan(0, MaxMessageBytes), out SockAddrNl sender);

                // Reject non-kernel Netlink senders (kernel uevents always have nl_pid == 0).
                if (sender.Pid != 0)
                {
                    continue;
                }

                if (res.IsSuccess)
                {
                    if (!UeventMessage.TryParse(buffer.AsSpan(0, res.Value), out UeventMessage? msg) || msg is null)
                    {
                        _pendingLoss ??= LinuxError.ProtocolError;
                    }
                    else if (ProcessUevent(msg))
                    {
                        count++;
                    }

                    continue;
                }

                if (res.Error == LinuxError.TryAgain)
                {
                    end = DrainEnd.Empty;
                    break;
                }

                // The messages after a loss can still be read. After any other error the socket cannot be trusted, and
                // sysfs is read instead for as long as it lasts.
                _pendingLoss ??= res.Error;
                if (res.Error != LinuxError.NoBufferSpace && res.Error != LinuxError.MessageTooLong)
                {
                    end = DrainEnd.Error;
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return count;
    }

    private LinuxResult<int> ReceiveFromSocket(Span<byte> buffer, out SockAddrNl sender)
    {
        using FdLease lease = _socketFd!.Borrow();
        return NetlinkSocket.Receive(lease.Fd, buffer, out sender, MsgFlags.DontWait);
    }

    /// <summary>
    /// Reconciles a parsed <see cref="UeventMessage"/> into the device inventory and raises <see cref="DeviceChanged"/>.
    /// </summary>
    /// <returns><see langword="true"/> if the uevent updated inventory state; <see langword="false"/> if ignored or stale.</returns>
    public bool ProcessUevent(UeventMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(message.DevPath) || string.IsNullOrWhiteSpace(message.Action) ||
            (SubsystemFilter is not null && SubsystemFilter != message.Subsystem))
        {
            return false;
        }

        DeviceChangeEvent? change = null;
        ulong seq = message.SeqNum ?? 0;

        lock (_lock)
        {
            // Retain a per-device high-water mark after removal. Events for
            // different devices can arrive out of sequence on different CPUs.
            if (_lastSequences.TryGetValue(message.DevPath, out ulong last) && seq <= last) return false;
            if (seq > 0) _lastSequences[message.DevPath] = seq;
            _devices.TryGetValue(message.DevPath, out DeviceNodeInfo? existing);
            if (existing is not null && seq > 0 && existing.LastSeqNum > seq)
            {
                // Ignore out-of-order stale uevent.
                return false;
            }

            if (string.Equals(message.Action, "remove", StringComparison.Ordinal))
            {
                if (existing is not null)
                {
                    _devices.Remove(message.DevPath);
                    change = new DeviceChangeEvent(DeviceChangeKind.Removed, existing);
                }
            }
            else if (string.Equals(message.Action, "add", StringComparison.Ordinal) ||
                     string.Equals(message.Action, "change", StringComparison.Ordinal) ||
                     string.Equals(message.Action, "bind", StringComparison.Ordinal))
            {
                var info = new DeviceNodeInfo(
                    message.DevPath,
                    message.Subsystem ?? existing?.Subsystem ?? string.Empty,
                    message.DevName ?? existing?.DevName,
                    message.Major ?? existing?.Major,
                    message.Minor ?? existing?.Minor,
                    seq,
                    message.Modalias ?? existing?.Modalias);

                _devices[message.DevPath] = info;
                change = new DeviceChangeEvent(existing is null ? DeviceChangeKind.Added : DeviceChangeKind.Changed, info);
            }
        }

        UeventReceived?.Invoke(message);

        if (change is not null)
        {
            DeviceChanged?.Invoke(change);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns a point-in-time snapshot of tracked devices, optionally filtered by <paramref name="subsystem"/>.
    /// </summary>
    public IReadOnlyList<DeviceNodeInfo> GetDevices(string? subsystem = null)
    {
        lock (_lock)
        {
            if (string.IsNullOrEmpty(subsystem))
            {
                return [.. _devices.Values];
            }

            var filtered = new List<DeviceNodeInfo>();
            foreach (DeviceNodeInfo dev in _devices.Values)
            {
                if (string.Equals(dev.Subsystem, subsystem, StringComparison.Ordinal))
                {
                    filtered.Add(dev);
                }
            }

            return filtered;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _socketFd?.Dispose();
        _socketFd = null;
    }
}
