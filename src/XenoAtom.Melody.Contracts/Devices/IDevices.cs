// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>The devices of the machine. The service that offers it also loads their drivers, and decides which group of users can open each one.</summary>
[MelodyContract("melody.devices", 1, Json = typeof(DevicesJson))]
public interface IDevices
{
    /// <summary>Gives all devices that the machine has now.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The devices, sorted by their path. A PC has hundreds.</returns>
    IAsyncEnumerable<DeviceEntry> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the devices of one subsystem now, then again after each event of one of them, also when a monitor is plugged into a card. A slow reader misses some states, but never the last one.
    /// The call fails with <see cref="JsonRpcErrorCodes.Exhausted"/> when the devices do not fit into one message, which has room for about 300. <see cref="ListAsync"/> then still gives them.
    /// </summary>
    /// <param name="subsystem">The name that the kernel gives to the subsystem, such as <c>input</c>, <c>drm</c> or <c>block</c>.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>All devices of the subsystem each time, sorted by their path. It is empty when there is none.</returns>
    [Idempotent]
    IAsyncEnumerable<DeviceEntry[]> WatchAsync(string subsystem, CancellationToken cancellationToken = default);
}

/// <summary>A device.</summary>
/// <param name="Path">Its folder in <c>/sys</c>, which names the device, such as <c>/devices/pci0000:00/0000:00:03.0</c>. The folder of a part, such as the partition of a disk, is in the one of the whole.</param>
/// <param name="Subsystem">The subsystem of the kernel that it belongs to, or an empty text without one.</param>
/// <param name="Name">What the device says of itself, such as the model of a disk. A PCI device says nothing, and has its name from the list of all makers. <see langword="null"/> without a name.</param>
/// <param name="Id">The maker and the model as numbers, such as <c>pci:8086:15f3</c>, or <see langword="null"/>.</param>
/// <param name="Driver">The driver that runs it, or <see langword="null"/> without one.</param>
/// <param name="File">Its file in <c>/dev</c>, such as <c>input/event3</c>, or <see langword="null"/> without one. It has its final owner and mode.</param>
public sealed record DeviceEntry(string Path, string Subsystem, string? Name, string? Id, string? Driver, string? File)
{
    /// <summary>
    /// Gets why the device does not work, for a person: "no driver in this image" or "firmware is missing: rtl_nic/rtl8125b-2.fw". <see langword="null"/> when nothing is known to be wrong.
    /// Only the devices at PCI (<c>pci</c>) and the interfaces of those at USB (<c>usb</c>) have it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Problem { get; init; }

    /// <summary>Gets the serial number of a whole disk, which is also printed on it: only ASCII letters, digits, and <c>-</c>, <c>_</c> or <c>.</c>. <see langword="null"/> when the disk does not tell one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Serial { get; init; }
}

/// <summary>The types of <see cref="IDevices"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(DeviceEntry))]
[JsonSerializable(typeof(DeviceEntry[]))]
public sealed partial class DevicesJson : JsonSerializerContext;
