// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.InputService;

/// <summary>Opens the devices that exist, takes them for the service, and reads each one when it has events. Everything runs on the loop of the service.</summary>
internal sealed class InputDevices(ServiceContext context, Keyboard keyboard, EventStream events)
{
    /// <summary>How long the service waits before it asks again for the devices. Each failure doubles it.</summary>
    internal static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(1), LastDelay = TimeSpan.FromMinutes(1);

    private const string EventFile = "input/event";

    /// <summary>The devices that are read, by their file.</summary>
    private readonly Dictionary<string, OpenDevice> _open = [];

    /// <summary>The paths of devices that are of no use, or that were read and are gone. The path of a device is never used again.</summary>
    private readonly HashSet<string> _skipped = [];

    /// <summary>The paths of devices with a warning in the log. Each new state tries them again.</summary>
    private readonly HashSet<string> _refused = [];

    private DeviceEntry[] _state = [];
    private int _lastId = Keyboard.CallsDevice;
    private bool _hasLocks;

    /// <summary>Opens the file of a device. A test replaces it.</summary>
    internal static Func<ServiceContext, string, LinuxResult<IInputFile>> OpenFile { get; set; } = static (context, file) => EvdevFile.Open(context.Loop, file);

    private sealed record OpenDevice(InputDevice Info, string Path, IInputFile File, DeviceDecoder Decoder);

    /// <summary>Gets the devices that are read, sorted by their number.</summary>
    internal InputDevice[] List() => [.. _open.Values.Select(static device => device.Info).OrderBy(static info => info.Id)];

    /// <summary>Follows the devices of the machine until the service stops.</summary>
    internal async Task WatchAsync(IDevices devices, CancellationToken stopping)
    {
        TimeSpan delay = FirstDelay;
        while (true)
        {
            try
            {
                await foreach (DeviceEntry[] state in devices.WatchAsync("input", stopping))
                {
                    delay = FirstDelay;
                    _state = state;
                    OpenNew();
                }
            }
            catch (JsonRpcException exception)
            {
                // The devices that are open go on meanwhile.
                context.Log.Warn($"The devices cannot be watched, next attempt in {delay.TotalSeconds:0} s: {exception.Message}");
            }

            await Task.Delay(delay, context.Time, stopping);
            delay = delay * 2 < LastDelay ? delay * 2 : LastDelay;
        }
    }

    /// <summary>Shows the locks on all keyboards.</summary>
    internal void ShowLocks()
    {
        _hasLocks = true;
        foreach (OpenDevice device in _open.Values)
        {
            if (device.File.Abilities.HasLights) device.File.SetLights(keyboard.Locks);
        }
    }

    /// <summary>Opens the devices that are not open. It closes none: the kernel tells the reader of a device that it is gone, and a state can be incomplete after a new start of <c>melody.devices</c>.</summary>
    private void OpenNew()
    {
        string[] paths = [.. _state.Select(static entry => entry.Path)];
        _skipped.IntersectWith(paths);
        _refused.IntersectWith(paths);
        foreach (DeviceEntry entry in _state)
        {
            if (IsEventFile(entry.File) && !_open.ContainsKey(entry.File) && !_skipped.Contains(entry.Path)) Open(entry, entry.File);
        }
    }

    private void Open(DeviceEntry entry, string fileName)
    {
        LinuxResult<IInputFile> opened = OpenFile(context, fileName);
        if (opened.IsError)
        {
            Refuse(entry, opened.Error);
            return;
        }

        IInputFile file = opened.Value;
        string name = entry.Name ?? "Unknown device";
        if (file.Abilities.Kind is not { } kind)
        {
            if (file.Abilities.IsTouchpad) context.Log.Warn($"The touchpad '{name}' ({fileName}) is not used: touchpads are not supported yet.");
            _skipped.Add(entry.Path);
            file.Dispose();
            return;
        }

        LinuxResult taken = file.Take();
        if (taken.IsError)
        {
            file.Dispose();
            Refuse(entry, taken.Error);
            return;
        }

        var info = new InputDevice(++_lastId, name, fileName, kind);
        var device = new OpenDevice(info, entry.Path, file, new DeviceDecoder(info.Id, file, keyboard, events));
        _open.Add(fileName, device);
        _refused.Remove(entry.Path);
        if (file.Abilities.HasLights) TakeLights(file);
        context.Log.Info($"Device {info.Id} is the {kind} '{name}' ({fileName}).");
        context.RunInBackground(stopping => ReadAsync(device, stopping));
    }

    /// <summary>The lights of the first keyboard tell which locks were on before the service started. The others then show the same.</summary>
    private void TakeLights(IInputFile file)
    {
        if (!_hasLocks) keyboard.Locks = file.ReadLights();
        _hasLocks = true;
        file.SetLights(keyboard.Locks);
    }

    private void Refuse(DeviceEntry entry, LinuxError error)
    {
        // It was unplugged meanwhile, and the next state does not have it.
        if (error == LinuxError.NoSuchFileOrDirectory || error == LinuxError.NoSuchDevice || error == LinuxError.NoSuchDeviceOrAddress) return;
        if (_refused.Add(entry.Path)) context.Log.Warn($"The device '{entry.Name}' ({entry.File}) cannot be used: {error}");
    }

    private async Task ReadAsync(OpenDevice device, CancellationToken stopping)
    {
        try
        {
            byte[] buffer = new byte[DeviceDecoder.BufferSize];
            while (true)
            {
                // One read for each turn of the loop, so a device that never ends does not hold up the others.
                await device.File.WaitAsync(stopping);
                LinuxResult<int> read = device.File.Read(buffer);
                if (read.IsError && read.Error != LinuxError.TryAgain && read.Error != LinuxError.Interrupted)
                {
                    context.Log.Info($"Device {device.Info.Id} is gone: {read.Error}");
                    break;
                }

                if (read.IsSuccess) device.Decoder.Decode(buffer.AsSpan(0, read.Value));
            }
        }
        finally
        {
            device.Decoder.ReleaseAll();
            device.File.Dispose();
            _open.Remove(device.Info.File);
            _skipped.Add(device.Path);
        }

        // Another device can already have the same file.
        OpenNew();
    }

    private static bool IsEventFile([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? file) =>
        file is not null && file.StartsWith(EventFile, StringComparison.Ordinal) && file.Length > EventFile.Length && !file.AsSpan(EventFile.Length).ContainsAnyExceptInRange('0', '9');
}
