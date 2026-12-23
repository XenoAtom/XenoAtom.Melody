// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.DevicesService;

/// <summary>The devices of one subsystem. It never changes: an event makes a new one.</summary>
internal sealed class DeviceList
{
    /// <summary>A message has at most 64 KiB, and some text is around the devices.</summary>
    internal const int MaxBytes = 60 * 1024;

    internal static readonly DeviceList Empty = new([]);

    internal DeviceList(IEnumerable<DeviceEntry> devices)
    {
        Devices = [.. devices.OrderBy(static device => device.Path, StringComparer.Ordinal)];
        FitsInMessage = JsonSerializer.SerializeToUtf8Bytes(Devices, DevicesJson.Default.DeviceEntryArray).Length <= MaxBytes;
    }

    /// <summary>Gets the devices, sorted by their path.</summary>
    internal DeviceEntry[] Devices { get; }

    /// <summary>Gets whether one message can hold all of them.</summary>
    internal bool FitsInMessage { get; }
}

/// <summary>The devices of the machine at one moment. It never changes.</summary>
internal sealed class DeviceTable
{
    internal static readonly DeviceTable Empty = new([]);

    private readonly Dictionary<string, DeviceList> _lists;

    private DeviceTable(Dictionary<string, DeviceList> lists) => _lists = lists;

    internal int Count => _lists.Values.Sum(static list => list.Devices.Length);

    /// <summary>Gets the devices of a subsystem. It is the same object until an event of the subsystem.</summary>
    internal DeviceList Get(string subsystem) => _lists.GetValueOrDefault(subsystem, DeviceList.Empty);

    internal DeviceEntry[] GetAll() => [.. _lists.Values.SelectMany(static list => list.Devices).OrderBy(static device => device.Path, StringComparer.Ordinal)];

    /// <summary>Makes a table with other devices in some subsystems.</summary>
    /// <param name="subsystems">The subsystems to replace, or <see langword="null"/> for all.</param>
    /// <param name="devices">Their devices now. A subsystem without devices is missing.</param>
    internal DeviceTable Replace(IReadOnlySet<string>? subsystems, Dictionary<string, List<DeviceEntry>> devices)
    {
        var lists = new Dictionary<string, DeviceList>(StringComparer.Ordinal);
        if (subsystems is not null)
        {
            foreach ((string subsystem, DeviceList list) in _lists)
            {
                if (!subsystems.Contains(subsystem)) lists.Add(subsystem, list);
            }
        }

        foreach ((string subsystem, List<DeviceEntry> list) in devices) lists.Add(subsystem, new DeviceList(list));
        return new DeviceTable(lists);
    }
}
