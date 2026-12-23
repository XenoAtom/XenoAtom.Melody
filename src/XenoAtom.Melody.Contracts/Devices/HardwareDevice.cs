// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Melody.Contracts;

/// <summary>A card or a device at USB, as a person sees it: with all its parts, and why it does not work.</summary>
/// <param name="Path">Its folder in <c>/sys</c>, as in <see cref="DeviceEntry.Path"/>.</param>
/// <param name="Id">The maker and the model as numbers, such as <c>8086:15f3</c>.</param>
/// <param name="Name">Its name, or <see langword="null"/> without one.</param>
/// <param name="Drivers">The drivers that run it or its parts. It is empty when there is none.</param>
/// <param name="Problem">Why it or one of its parts does not work, or <see langword="null"/> when nothing is known to be wrong. See <see cref="DeviceEntry.Problem"/>.</param>
public sealed record HardwareDevice(string Path, string Id, string? Name, string[] Drivers, string? Problem)
{
    /// <summary>The number for the maker "Linux", whose devices at USB are the connectors of the machine.</summary>
    private const string LinuxMaker = "1d6b:";

    /// <summary>Gets the hardware from all devices of a machine.</summary>
    /// <param name="devices">What <see cref="IDevices.ListAsync"/> gives.</param>
    /// <returns>First the cards, then the devices at USB, each in the order of their path.</returns>
    public static HardwareDevice[] From(IEnumerable<DeviceEntry> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ILookup<string, DeviceEntry> groups = devices.OrderBy(static device => device.Path, StringComparer.Ordinal).ToLookup(static device => device.Subsystem, StringComparer.Ordinal);
        // The interfaces of a USB device are in its folder, and have no numbers of their own.
        ILookup<string, DeviceEntry> parts = groups["usb"].Where(static device => device.Id is null).ToLookup(static device => device.Path[..device.Path.LastIndexOf('/')], StringComparer.Ordinal);
        return
        [
            .. groups["pci"].Where(static device => device.Id is not null).Select(static device => Create(device, [device])),
            .. groups["usb"].Where(static device => device.Id is not null).Select(device => Create(device, [.. parts[device.Path]])).Where(static device => !device.Id.StartsWith(LinuxMaker, StringComparison.Ordinal)),
        ];

        static HardwareDevice Create(DeviceEntry device, DeviceEntry[] parts) => new(device.Path, device.Id![(device.Id!.IndexOf(':') + 1)..], device.Name,
            [.. parts.Select(static part => part.Driver).OfType<string>().Distinct(StringComparer.Ordinal)],
            string.Join(", ", parts.Select(static part => part.Problem).OfType<string>().Distinct(StringComparer.Ordinal)) is { Length: > 0 } problem ? problem : null);
    }

    /// <summary>Makes a text with a line for each device. A device that does not work has an exclamation mark before it.</summary>
    /// <param name="devices">The devices.</param>
    /// <returns>The lines, without a line break at the end.</returns>
    public static string Format(IReadOnlyList<HardwareDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        int width = devices.Select(static device => GetName(device).Length).DefaultIfEmpty().Max();
        var text = new StringBuilder();
        foreach (HardwareDevice device in devices)
        {
            if (text.Length > 0) text.Append('\n');
            text.Append(device.Problem is null ? "  " : "! ").Append(device.Id).Append("  ").Append(GetName(device).PadRight(width)).Append("  ")
                .AppendJoin(", ", device.Problem is null ? device.Drivers : [.. device.Drivers, device.Problem]);
            while (text[^1] == ' ') text.Length--;
        }

        return text.ToString();

        static string GetName(HardwareDevice device) => device.Name ?? "(no name)";
    }
}
