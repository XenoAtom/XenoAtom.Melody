// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Melody.Devices;

namespace XenoAtom.Melody.Input;

/// <summary>
/// Manages attached Linux <c>evdev</c> input devices, synchronizes display dimensions across tablet/touch
/// readers, reconciles hotplug events from <see cref="UeventMonitor"/>, and dispatches normalized events.
/// </summary>
public sealed class InputManager : IDisposable
{
    private readonly Dictionary<string, EvdevReader> _readers = new(StringComparer.Ordinal);
    private readonly Func<string, EvdevReader?> _open;
    private int _displayWidth;
    private int _displayHeight;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="InputManager"/> with the initial display pixel dimensions.
    /// </summary>
    public InputManager(int displayWidth = 1280, int displayHeight = 720)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(displayWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(displayHeight);
        _displayWidth = displayWidth;
        _displayHeight = displayHeight;
        _open = OpenReader;
    }

    /// <summary>Initializes a manager that opens devices with <paramref name="open"/>, for tests.</summary>
    internal InputManager(Func<string, EvdevReader?> open)
        : this()
    {
        _open = open;
    }

    /// <summary>Gets the number of currently attached <see cref="EvdevReader"/> instances.</summary>
    public int DeviceCount => _readers.Count;

    /// <summary>Gets the active display width in pixels.</summary>
    public int DisplayWidth => _displayWidth;

    /// <summary>Gets the active display height in pixels.</summary>
    public int DisplayHeight => _displayHeight;

    /// <summary>
    /// Updates display pixel dimensions across all attached <see cref="EvdevReader"/>s.
    /// </summary>
    public void SetDisplaySize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _displayWidth = width;
        _displayHeight = height;
        foreach (EvdevReader reader in _readers.Values)
        {
            reader.SetDisplaySize(width, height);
        }
    }

    /// <summary>
    /// Registers an <see cref="EvdevReader"/> directly (useful for tests or pre-opened device FDs).
    /// </summary>
    public void AddReader(EvdevReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        reader.SetDisplaySize(_displayWidth, _displayHeight);
        if (_readers.TryGetValue(reader.DeviceId, out EvdevReader? existing))
        {
            if (ReferenceEquals(existing, reader)) return;
            existing.Dispose();
        }

        _readers[reader.DeviceId] = reader;
    }

    /// <summary>
    /// Attempts to open a Linux <c>/dev/input/event*</c> node non-blockingly and attach an <see cref="EvdevReader"/>.
    /// </summary>
    public bool TryAttachDeviceNode(string devicePath)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (!IsEventNodePath(devicePath))
        {
            return false;
        }

        if (_readers.ContainsKey(devicePath))
        {
            return true;
        }

        if (_open(devicePath) is not { } reader)
        {
            return false;
        }

        _readers[devicePath] = reader;
        return true;
    }

    private EvdevReader? OpenReader(string devicePath)
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return null;
        }

        OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.NonBlocking | OpenFlags.CloExec | OpenFlags.NoFollow,
            resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        var openRes = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(devicePath), in how);
        return openRes.IsError ? null : new EvdevReader(devicePath, _displayWidth, _displayHeight, openRes.Value);
    }

    /// <summary>
    /// Detaches and disposes a device reader by its <paramref name="deviceId"/>, emitting disconnect/key-up events.
    /// </summary>
    public bool DetachDevice(string deviceId, List<MelodyInputEvent>? disconnectEvents = null)
    {
        if (!_readers.Remove(deviceId, out EvdevReader? reader))
        {
            return false;
        }

        if (disconnectEvents is not null)
        {
            reader.HandleDisconnect(disconnectEvents);
        }

        reader.Dispose();
        return true;
    }

    /// <summary>
    /// Reconciles a <see cref="DeviceChangeEvent"/> from <see cref="UeventMonitor"/> for the <c>input</c> subsystem.
    /// </summary>
    public void HandleUeventChange(DeviceChangeEvent change, List<MelodyInputEvent>? disconnectEvents = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (!string.Equals(change.Device.Subsystem, "input", StringComparison.Ordinal))
        {
            return;
        }

        string? fullPath = change.Device.FullDevicePath;
        if (fullPath is null || !IsEventNodePath(fullPath))
        {
            return;
        }

        if (change.Kind == DeviceChangeKind.Removed)
        {
            DetachDevice(fullPath, disconnectEvents);
        }
        else
        {
            // A change can also need a reader: a sysfs scan may see a device next to the one it replaces, whose removal
            // then detaches the reader of their common name before the event of the new device.
            TryAttachDeviceNode(fullPath);
        }
    }

    private static bool IsEventNodePath(string? path) =>
        path is not null && path.StartsWith("/dev/input/event", StringComparison.Ordinal) &&
        path.Length > "/dev/input/event".Length &&
        path.AsSpan("/dev/input/event".Length).IndexOfAnyExceptInRange('0', '9') < 0;

    /// <summary>
    /// Polls all attached Linux evdev devices and appends normalized events to <paramref name="output"/>,
    /// automatically detaching unplugged devices.
    /// </summary>
    public void PollAll(List<MelodyInputEvent> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        List<string>? disconnected = null;
        foreach (KeyValuePair<string, EvdevReader> pair in _readers)
        {
            if (!pair.Value.PollLinuxDevice(output))
            {
                disconnected ??= [];
                disconnected.Add(pair.Key);
            }
        }

        if (disconnected is not null)
        {
            foreach (string id in disconnected)
            {
                if (_readers.Remove(id, out EvdevReader? dead))
                {
                    dead.Dispose();
                }
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (EvdevReader reader in _readers.Values)
        {
            reader.Dispose();
        }

        _readers.Clear();
    }
}
