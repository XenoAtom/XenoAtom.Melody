// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text.RegularExpressions;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.DevicesService;

/// <summary>
/// Adds to the devices at PCI and USB what costs more to find: the name of a card, and why a device does not work. It works only when a client asks for these devices, so the start of the
/// machine does not wait for it.
/// </summary>
/// <param name="machine">Where the kernel shows its devices, and the names of the cards.</param>
/// <param name="getModules">Gives the modules of the image, or <see langword="null"/> without any.</param>
/// <param name="kernelLog">Has the messages of the kernel. Without it, nobody knows which firmware is missing.</param>
/// <param name="time">The clock.</param>
/// <param name="logger">Where it says that the kernel log cannot be read.</param>
internal sealed partial class DeviceDetails(DeviceMachine machine, Func<KernelModuleDatabase?> getModules, ILog? kernelLog, TimeProvider time, Logger logger)
{
    /// <summary>The devices are more important than why one of them does not work.</summary>
    internal static readonly TimeSpan LogLimit = TimeSpan.FromSeconds(2);

    /// <summary>A driver can ask for many files. The first ones are enough to find the package.</summary>
    private const int MaxFiles = 3;

    private readonly PciNames _names = new(machine.PciNamesFile);

    /// <summary>Gets whether there can be more to say about the devices of a subsystem.</summary>
    internal static bool Concerns(string subsystem) => subsystem is "pci" or "usb";

    /// <summary>Adds the names and the problems.</summary>
    /// <param name="devices">The devices. All interfaces of a USB device have to be there with it.</param>
    /// <param name="cancellationToken">Ends the work.</param>
    /// <returns>The same devices in the same order.</returns>
    internal async Task<DeviceEntry[]> CompleteAsync(DeviceEntry[] devices, CancellationToken cancellationToken)
    {
        if (!Array.Exists(devices, static device => Concerns(device.Subsystem))) return devices;
        List<string> messages = await ReadKernelLogAsync(cancellationToken);
        return await Task.Run(() => Complete(devices, messages), cancellationToken);
    }

    private DeviceEntry[] Complete(DeviceEntry[] devices, List<string> messages)
    {
        ILookup<string, Failure> failures = messages.Select(Failure.Parse).OfType<Failure>().ToLookup(static failure => failure.Device, StringComparer.Ordinal);
        Dictionary<string, string> names = _names.Find([.. devices.Select(GetPciNumbers).OfType<string>()]);
        // Many devices have a part that only the program of their maker knows, beside those that work, such as the lights of a keyboard.
        HashSet<string> working = [.. devices.Where(static device => device is { Subsystem: "usb", Driver: not null } && IsInterface(device)).Select(static device => GetParent(device.Path))];
        return [.. devices.Select(device => Concerns(device.Subsystem)
            ? device with { Name = GetPciNumbers(device) is { } numbers ? names.GetValueOrDefault(numbers) : device.Name, Problem = FindProblem(device, failures[GetName(device.Path)], working) }
            : device)];
    }

    private string? FindProblem(DeviceEntry device, IEnumerable<Failure> failures, HashSet<string> working)
    {
        // The port could have had another device before. This one has the same place, but often another driver.
        Failure[] own = [.. failures.Where(failure => device.Driver is null || failure.Driver == device.Driver)];
        string[] files = [.. own.Where(static failure => failure.File is not null).Select(static failure => failure.File!).Distinct(StringComparer.Ordinal)];
        if (files.Length > 0) return $"firmware is missing: {string.Join(", ", files.Take(MaxFiles))}{(files.Length > MaxFiles ? $" and {files.Length - MaxFiles} more" : "")}";
        if (device.Driver is not null || !NeedsDriver(device, working)) return null;
        if (own is [.., var last]) return $"the driver {last.Driver} has failed: {last.Error}";

        string[] drivers = ReadText(device, "modalias") is { } modalias && getModules() is { } modules ? [.. modules.ResolveTargets(modalias).Select(static module => module.ModuleName)] : [];
        return drivers.Length == 0 ? "no driver in this image" : $"the driver {string.Join(" or ", drivers)} did not take it";
    }

    /// <summary>
    /// Gets whether a person would miss something without a driver. A PC has many devices that work without one, such as bridges, or that only the firmware uses.
    /// </summary>
    private bool NeedsDriver(DeviceEntry device, HashSet<string> working)
    {
        if (device.Subsystem == "usb")
        {
            // Updates of the firmware, descriptions of a plug, and measurements are no functions of the device.
            return IsInterface(device) && ReadText(device, "bInterfaceClass") switch
            {
                null or "fe" or "11" or "dc" => false,
                "ff" => !working.Contains(GetParent(device.Path)),
                _ => true,
            };
        }

        if (ReadText(device, "class") is not { } text || !text.StartsWith("0x", StringComparison.Ordinal) || !uint.TryParse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint number)) return false;
        return (number >> 16) switch
        {
            0x01 or 0x02 or 0x03 or 0x04 or 0x09 or 0x0D => true, // Disks, network, graphics, sound and video, input, wireless
            0x07 => (number >> 8 & 0xFF) <= 0x03, // Serial and parallel ports, and modems. The others belong to the management of the board.
            0x08 => (number >> 8 & 0xFF) == 0x05, // Readers of SD cards
            0x0C => (number >> 8 & 0xFF) == 0x03, // USB
            _ => false,
        };
    }

    /// <summary>Reads the warnings of the kernel since its start. An empty list has no meaning: the log can be gone.</summary>
    private async Task<List<string>> ReadKernelLogAsync(CancellationToken cancellationToken)
    {
        List<string> messages = [];
        if (kernelLog is null) return messages;
        using var limit = new CancellationTokenSource(LogLimit, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            await foreach (LogEntry entry in kernelLog.QueryAsync(new LogQuery(Level: LogLevel.Warn, Component: "kernel", Count: 1000), either.Token)) messages.Add(entry.Text);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.Warn($"The messages of the kernel cannot be read, so a missing firmware is not visible at its device: {exception.Message}");
        }

        return messages;
    }

    private static string? GetPciNumbers(DeviceEntry device) => device is { Subsystem: "pci", Id: { } id } ? id["pci:".Length..] : null;

    // The numbers belong to the whole device.
    private static bool IsInterface(DeviceEntry device) => device.Id is null;

    private static string GetName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string GetParent(string path) => path[..path.LastIndexOf('/')];

    private string? ReadText(DeviceEntry device, string file) => DeviceReader.ReadText(Path.Combine(machine.SysfsRoot, device.Path.TrimStart('/')), file);

    /// <summary>What the kernel says about a device that does not work.</summary>
    /// <param name="Device">Its name at its bus, such as <c>0000:03:00.0</c> or <c>2-1:1.0</c>.</param>
    /// <param name="Driver">The driver.</param>
    /// <param name="File">The firmware that is missing, or <see langword="null"/> when the driver has failed.</param>
    /// <param name="Error">The error.</param>
    private sealed partial record Failure(string Device, string Driver, string? File, LinuxError Error)
    {
        internal static Failure? Parse(string message)
        {
            Match match = Message.Match(message);
            if (!match.Success || !int.TryParse(match.Groups["error"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out int error)) return null;
            return new Failure(match.Groups["device"].Value, match.Groups["driver"].Value, match.Groups["file"] is { Success: true } file ? file.Value : null, new LinuxError(error));
        }

        [GeneratedRegex(@"^(?<driver>\S+) (?<device>\S+): (Direct firmware load for (?<file>\S+)|probe with driver \S+) failed with error -(?<error>[0-9]+)$", RegexOptions.ExplicitCapture | RegexOptions.CultureInvariant)]
        private static partial Regex Message { get; }
    }
}
