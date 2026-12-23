// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Input;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Gives the input devices of the machine to an <see cref="InputManager"/>, also those that come later.</summary>
internal sealed class InputDevices : IDisposable
{
    private static readonly Logger Log = LogManager.GetLogger("input");

    private readonly InputManager _input;

    // The loop that polls it can also draw the frames.
    private readonly UeventMonitor _monitor = new() { SubsystemFilter = "input", DrainTimeLimit = TimeSpan.FromMilliseconds(4) };

    /// <summary>Finds the devices.</summary>
    /// <param name="input">Reads the devices. It belongs to the caller.</param>
    /// <param name="events">Gets the events that end what a device had begun, when it is removed.</param>
    internal InputDevices(InputManager input, List<MelodyInputEvent> events)
    {
        _input = input;
        _monitor.DeviceChanged += change => input.HandleUeventChange(change, events);
        _monitor.EventsLost += ReconcileAfterLoss;

        LinuxResult subscribed = _monitor.Subscribe();
        if (subscribed.IsError) Log.Warn($"NETLINK_KOBJECT_UEVENT subscribe failed ({subscribed.Error}); falling back to static coldplug.");

        // Subscribe-before-coldplug guarantees no missed hotplug devices.
        _monitor.EnumerateSysfsColdplug(["input"]);

        // Also attach any /dev/input/event* nodes not yet attached via sysfs coldplug.
        if (Directory.Exists("/dev/input"))
        {
            try
            {
                foreach (string path in Directory.EnumerateFiles("/dev/input", "event*")) input.TryAttachDeviceNode(path);
            }
            catch (IOException)
            {
            }
        }

        Log.Info($"Input subsystem initialized ({input.DeviceCount} evdev device(s) attached).");
    }

    /// <summary>Looks for devices that have come or gone. It does not wait.</summary>
    internal void Poll() => _monitor.PollPendingEvents();

    /// <summary>Stops looking for devices.</summary>
    public void Dispose() => _monitor.Dispose();

    private void ReconcileAfterLoss(LinuxError cause)
    {
        DeviceInventoryChanges changes = _monitor.EnumerateSysfsColdplug(["input"]);
        Log.Warn($"Hotplug events were lost ({cause}). Read the input devices again from sysfs: {changes.Added} added, {changes.Changed} changed, {changes.Removed} removed, {_input.DeviceCount} evdev device(s) attached.");
    }
}
