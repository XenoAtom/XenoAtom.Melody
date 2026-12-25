// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Net;

namespace XenoAtom.Melody.DevicesService;

/// <summary>Works on the devices. One step runs at a time, on any thread, and returns the devices after it.</summary>
internal sealed class DeviceWorker
{
    /// <summary>The devices are read again at most this often after lost events.</summary>
    internal static readonly TimeSpan LossInterval = UeventMonitor.MinLossInterval;

    private readonly DeviceMachine _machine;
    private readonly DeviceManager _devices;
    private readonly DriverLoader _drivers;
    private readonly Logger _log;
    private readonly HashSet<string> _changed = new(StringComparer.Ordinal);
    private bool _isAllChanged = true;
    private DeviceTable _table = DeviceTable.Empty;

    internal DeviceWorker(DeviceMachine machine, Logger log)
    {
        _machine = machine;
        _log = log;
        _drivers = new DriverLoader(machine.LoadModule, machine.DriverLimit, log);
        _devices = new DeviceManager(new ModuleLoader(_drivers.Load), machine.Files, machine.Events);
        machine.Events.UeventReceived += OnEvent;
        machine.Events.DeviceChanged += OnChange;
        machine.Events.EventsLost += OnLoss;
    }

    /// <summary>Gets whether events were lost and the devices were not read again since. Only between two steps.</summary>
    internal bool HasLostEvents => _machine.Events.IsLossPending;

    /// <summary>Gets the modules of the image, or <see langword="null"/> before <see cref="LoadDrivers"/>. From any thread.</summary>
    internal KernelModuleDatabase? Modules => _devices.ModuleDatabase;

    /// <summary>Tells which drivers have not answered. From any thread.</summary>
    internal string DescribeDrivers() => _drivers.Describe();

    /// <summary>Takes over the devices that are already there. It loads no driver, so nothing can hold it up, and what an earlier instance has missed is right again.</summary>
    internal DeviceTable ReadDevices()
    {
        _devices.TakeOver(_machine.SysfsRoot, _machine.DevRoot);
        return Update();
    }

    /// <summary>Loads the drivers of all devices, and of those that appear behind them meanwhile.</summary>
    internal DeviceTable LoadDrivers()
    {
        DeviceManagerReport report = _devices.ReloadModulesAndColdplug(_machine.ModulesFolder, waveSettleDelay: TimeSpan.Zero);
        foreach (string warning in report.Warnings) _log.Warn(warning);
        DeviceTable table = Update();
        if (HasFreeScreenOfFirmware(table)) LoadDriverOfFirmwareScreen();
        return table;
    }

    /// <summary>
    /// Finds the screen that the firmware has set up. The kernel removes this device when the driver of a card takes the screen, now or later. On x64, its driver is built in and already has it.
    /// </summary>
    private static bool HasFreeScreenOfFirmware(DeviceTable table) =>
        table.Get("platform").Devices.Any(static device => device.Driver is null && Path.GetFileName(device.Path).StartsWith("simple-framebuffer.", StringComparison.Ordinal));

    // The module does not name the device that it is for, so no coldplug loads it.
    private void LoadDriverOfFirmwareScreen()
    {
        const string Driver = "simpledrm";
        ModuleLoadReport report = _devices.LoadDrivers([Driver]);
        foreach (ModuleLoadItemResult item in report.Items.Where(static item => !item.Loaded)) _log.Warn($"Failed to load kernel module '{item.ModulePath}': {item.Error}");
        if (report.Items.Count == 0) _log.Warn($"No driver has a screen, and the image has no '{Driver}' for the one of the firmware.");
        else if (report.Items.All(static item => item.Loaded)) _log.Info($"Loaded '{Driver}', because no other driver has taken the screen of the firmware.");
    }

    /// <summary>Handles the events that wait.</summary>
    internal DeviceTable HandleEvents()
    {
        _devices.PollHotplugEvents();
        return Update();
    }

    // Also what changes nothing in the inventory, such as a driver that lets its device go.
    private void OnEvent(UeventMessage message) => _changed.Add(message.Subsystem ?? "");

    private void OnChange(DeviceChangeEvent change) => _changed.Add(change.Device.Subsystem);

    // One of the lost events can be the only sign of a change, such as a monitor that was plugged in.
    private void OnLoss(LinuxError cause) => _isAllChanged = true;

    private DeviceTable Update()
    {
        if (!_isAllChanged && _changed.Count == 0) return _table;
        var groups = new Dictionary<string, List<DeviceEntry>>(StringComparer.Ordinal);
        foreach (DeviceNodeInfo device in _machine.Events.GetDevices())
        {
            // The kernel also sends events for modules and drivers. The queues of a network card are in its folder, but only their events name them.
            if (!device.DevPath.StartsWith("/devices/", StringComparison.Ordinal) || device.Subsystem == "queues") continue;
            if (!_isAllChanged && !_changed.Contains(device.Subsystem)) continue;
            if (!groups.TryGetValue(device.Subsystem, out List<DeviceEntry>? group)) groups.Add(device.Subsystem, group = []);
            group.Add(DeviceReader.Read(device, _machine.SysfsRoot));
        }

        _table = _table.Replace(_isAllChanged ? null : _changed, groups);
        _isAllChanged = false;
        _changed.Clear();
        return _table;
    }
}
