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
/// Subscribes to <c>NETLINK_KOBJECT_UEVENT</c> before enumerating <c>sysfs</c> and reconciles
/// coldplug + hotplug device events without race windows.
/// </summary>
public sealed class UeventMonitor : IDisposable
{
    /// <summary>Kernel uevent multicast group (<c>1u</c>).</summary>
    public const uint KernelUeventGroup = 1u;

    private readonly object _lock = new();
    private readonly Dictionary<string, DeviceNodeInfo> _devices = new(StringComparer.Ordinal);
    private OwnedFd? _socketFd;
    private int _disposed;
    private readonly Dictionary<string, ulong> _lastSequences = new(StringComparer.Ordinal);

    /// <summary>
    /// Raised whenever a device is added, changed, or removed during coldplug or hotplug reconciliation.
    /// </summary>
    public event Action<DeviceChangeEvent>? DeviceChanged;

    /// <summary>
    /// Raised for every valid non-stale kernel <see cref="UeventMessage"/> received via <see cref="ProcessUevent"/>
    /// (including bus-level <c>MODALIAS</c> events that do not carry a <c>DEVNAME</c>).
    /// </summary>
    public event Action<UeventMessage>? UeventReceived;

    /// <summary>Gets a value indicating whether the monitor currently holds an open Netlink uevent socket.</summary>
    public bool IsSubscribed => _socketFd is not null && !_socketFd.IsClosed;

    /// <summary>
    /// Opens and binds a non-blocking <c>NETLINK_KOBJECT_UEVENT</c> socket.
    /// Always call this BEFORE <see cref="EnumerateSysfsColdplug"/> to avoid missing hotplug events.
    /// </summary>
    public LinuxResult Subscribe()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_socketFd is not null)
        {
            return LinuxResult.Success;
        }

        var res = NetlinkSocket.Create(NetlinkProtocol.KObjectUevent, KernelUeventGroup, nonBlocking: true);
        if (res.IsError)
        {
            return res.Error;
        }

        _socketFd = res.Value;
        return LinuxResult.Success;
    }

    /// <summary>
    /// Enumerates <c>/sys/class/&lt;subsystem&gt;</c> uevent files for <paramref name="subsystems"/>
    /// and reconciles them into the device inventory without overwriting newer uevent records.
    /// </summary>
    /// <param name="subsystems">Subsystems to scan (for example <c>["input", "drm", "block"]</c>).</param>
    /// <param name="sysfsRoot">Sysfs mount root (defaults to <c>/sys</c>).</param>
    public void EnumerateSysfsColdplug(IEnumerable<string> subsystems, string sysfsRoot = "/sys")
    {
        ArgumentNullException.ThrowIfNull(subsystems);
        var discovered = new List<DeviceNodeInfo>();

        foreach (string subsystem in subsystems)
        {
            string classDir = Path.Combine(sysfsRoot, "class", subsystem);
            if (!Directory.Exists(classDir))
            {
                continue;
            }

            foreach (string entryDir in Directory.EnumerateDirectories(classDir))
            {
                string ueventPath = Path.Combine(entryDir, "uevent");
                if (!File.Exists(ueventPath))
                {
                    continue;
                }

                try
                {
                    string devName = string.Empty;
                    int? major = null;
                    int? minor = null;
                    foreach (string line in File.ReadLines(ueventPath))
                    {
                        int eq = line.IndexOf('=');
                        if (eq <= 0)
                        {
                            continue;
                        }

                        string k = line[..eq];
                        string v = line[(eq + 1)..];
                        if (k == "DEVNAME")
                        {
                            devName = v;
                        }
                        else if (k == "MAJOR" && int.TryParse(v, out int maj))
                        {
                            major = maj;
                        }
                        else if (k == "MINOR" && int.TryParse(v, out int min))
                        {
                            minor = min;
                        }
                    }

                    string resolved = new DirectoryInfo(entryDir).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? entryDir;
                    string relative = Path.GetRelativePath(Path.GetFullPath(sysfsRoot), resolved).Replace('\\', '/');
                    if (relative.StartsWith("../", StringComparison.Ordinal) || relative == "..") continue;
                    string devPath = "/" + relative;
                    discovered.Add(new DeviceNodeInfo(
                        devPath,
                        subsystem,
                        string.IsNullOrEmpty(devName) ? null : devName,
                        major,
                        minor,
                        LastSeqNum: 0));
                }
                catch (IOException)
                {
                }
            }
        }

        ApplyColdplugSnapshot(discovered);
    }

    /// <summary>
    /// Reconciles a coldplug snapshot of devices into the inventory without clobbering entries
    /// already updated by a higher-sequence live uevent.
    /// </summary>
    public void ApplyColdplugSnapshot(IEnumerable<DeviceNodeInfo> snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var events = new List<DeviceChangeEvent>();

        lock (_lock)
        {
            foreach (DeviceNodeInfo device in snapshot)
            {
                if (string.IsNullOrWhiteSpace(device.DevPath))
                {
                    continue;
                }

                if (!_devices.TryGetValue(device.DevPath, out DeviceNodeInfo? existing))
                {
                    _devices[device.DevPath] = device;
                    events.Add(new DeviceChangeEvent(DeviceChangeKind.Added, device));
                }
                else if (existing.LastSeqNum == 0 && existing != device)
                {
                    _devices[device.DevPath] = device;
                    events.Add(new DeviceChangeEvent(DeviceChangeKind.Changed, device));
                }
            }
        }

        foreach (DeviceChangeEvent ev in events)
        {
            DeviceChanged?.Invoke(ev);
        }
    }

    /// <summary>
    /// Drains all currently queued kernel uevents from the non-blocking Netlink socket.
    /// Verifies <c>sender.Pid == 0</c> so spoofed userspace Netlink packets are rejected.
    /// </summary>
    /// <returns>The number of valid kernel uevents processed.</returns>
    public int PollPendingEvents()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_socketFd is null)
        {
            return 0;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(8192);
        int count = 0;

        try
        {
            using FdLease lease = _socketFd.Borrow();
            while (true)
            {
                var res = NetlinkSocket.Receive(lease.Fd, buffer.AsSpan(0, 8192), out SockAddrNl sender, MsgFlags.DontWait);
                if (res.IsError)
                {
                    break;
                }

                // Reject non-kernel Netlink senders (kernel uevents always have nl_pid == 0).
                if (sender.Pid != 0)
                {
                    continue;
                }

                if (UeventMessage.TryParse(buffer.AsSpan(0, res.Value), out UeventMessage? msg) && msg is not null)
                {
                    if (ProcessUevent(msg))
                    {
                        count++;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return count;
    }

    /// <summary>
    /// Reconciles a parsed <see cref="UeventMessage"/> into the device inventory and raises <see cref="DeviceChanged"/>.
    /// </summary>
    /// <returns><see langword="true"/> if the uevent updated inventory state; <see langword="false"/> if ignored or stale.</returns>
    public bool ProcessUevent(UeventMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(message.DevPath) || string.IsNullOrWhiteSpace(message.Action))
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
