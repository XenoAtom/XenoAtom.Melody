// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using KernelEvent = XenoAtom.Melody.Linux.Devices.InputEvent;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>An input device that the test plugs in with <c>/dev/uinput</c>. For the kernel it is a real one, and it is gone when this is disposed. It needs root on Melody's kernel.</summary>
internal sealed class UinputDevice : IDisposable
{
    /// <summary>The largest value of both absolute axes.</summary>
    internal const int AxisMaximum = 32767;

    private const byte SetUpAxis = 4, SetKey = 101, SetMovement = 102, SetAxis = 103, SetLight = 105, SetProperty = 110;

    private readonly OwnedFd _descriptor;

    /// <summary>Plugs in a device with the vendor 1234 and the product 5678.</summary>
    /// <param name="name">The name.</param>
    /// <param name="keys">The keys and buttons.</param>
    /// <param name="movements">The relative axes.</param>
    /// <param name="axes">The absolute axes, from 0 to <see cref="AxisMaximum"/>.</param>
    /// <param name="lights">The lights.</param>
    /// <param name="ranges">More absolute axes, with all that the kernel tells of them.</param>
    /// <param name="properties">What kind of pointer it is.</param>
    internal UinputDevice(string name, int[] keys, int[]? movements = null, int[]? axes = null, int[]? lights = null, (int Axis, EvdevAbsInfo Range)[]? ranges = null, int[]? properties = null)
    {
        SandboxMachine.Shell("modprobe uinput && modprobe evdev");
        OpenHow how = OpenHow.Create(OpenFlags.WriteOnly | OpenFlags.CloExec);
        _descriptor = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/uinput"u8, in how).ThrowIfError("open uinput");
        Declare(EvdevEventType.Key, SetKey, keys);
        Declare(EvdevEventType.Rel, SetMovement, movements ?? []);
        Declare(EvdevEventType.Abs, SetAxis, [.. axes ?? [], .. (ranges ?? []).Select(static item => item.Axis)]);
        Declare(EvdevEventType.Led, SetLight, lights ?? []);
        foreach (int property in properties ?? []) Control(LinuxIoctl.IoW((byte)'U', SetProperty, sizeof(int)), property, "UI_SET_PROPBIT");

        // struct uinput_user_dev: the name, the bus, the vendor, the product, the version, the effects, and the largest value of each axis. The smallest values and the rest stay 0.
        const int IdOffset = 80, MaximumOffset = IdOffset + (4 * sizeof(ushort)) + sizeof(int);
        byte[] description = new byte[MaximumOffset + (4 * 64 * sizeof(int))];
        Encoding.UTF8.GetBytes(name, description);
        BitConverter.TryWriteBytes(description.AsSpan(IdOffset), (ushort)6); // BUS_VIRTUAL
        BitConverter.TryWriteBytes(description.AsSpan(IdOffset + 2), (ushort)0x1234);
        BitConverter.TryWriteBytes(description.AsSpan(IdOffset + 4), (ushort)0x5678);
        foreach (int axis in axes ?? []) BitConverter.TryWriteBytes(description.AsSpan(MaximumOffset + (axis * sizeof(int))), AxisMaximum);
        Write(description);
        foreach ((int axis, EvdevAbsInfo range) in ranges ?? [])
        {
            using FdLease lease = _descriptor.Borrow();
            LinuxIoctl.InvokeWrite(lease.Fd, LinuxIoctl.IoW<AxisSetup>((byte)'U', SetUpAxis), new AxisSetup { Axis = (ushort)axis, Range = range }).ThrowIfError("UI_ABS_SETUP");
        }

        Control(LinuxIoctl.Io((byte)'U', 1), 0, "UI_DEV_CREATE");
    }

    /// <summary>Does for a new device what <c>melody.devices</c> does: gives its file to the group that reads the input.</summary>
    /// <param name="name">The name of the device.</param>
    /// <returns>Its path in <c>/sys</c>, and its file in <c>/dev</c>.</returns>
    internal static (string Path, string File) GiveToInput(string name)
    {
        string path = SandboxMachine.Shell($"for d in /sys/class/input/event*; do [ \"$(cat $d/device/name)\" = '{name}' ] && readlink -f $d; done; true");
        Assert.IsFalse(path.Contains('\n'), path);
        string file = $"input/{Path.GetFileName(path)}";
        SandboxMachine.Shell($"chown 0:97 /dev/{file} && chmod 660 /dev/{file}");
        return (path["/sys".Length..], file);
    }

    /// <summary>Sends events as one packet.</summary>
    internal void Send(params ReadOnlySpan<(EvdevEventType Type, int Code, int Value)> events) => Send(TimeSpan.Zero, events);

    /// <summary>Sends events as one packet that has happened at a time.</summary>
    /// <param name="time">The time of the monotonic clock. The kernel takes one of the last 10 seconds, and otherwise the current one.</param>
    /// <param name="events">The events.</param>
    internal void Send(TimeSpan time, params ReadOnlySpan<(EvdevEventType Type, int Code, int Value)> events)
    {
        Span<KernelEvent> packet = new KernelEvent[events.Length + 1];
        for (int i = 0; i < events.Length; i++) packet[i] = new KernelEvent { Type = events[i].Type, Code = (ushort)events[i].Code, Value = events[i].Value };
        packet[^1] = new KernelEvent { Type = EvdevEventType.Syn };
        foreach (ref KernelEvent item in packet) (item.Seconds, item.Microseconds) = ((long)time.TotalSeconds, (long)time.TotalMicroseconds % 1_000_000);
        Write(MemoryMarshal.AsBytes(packet));
    }

    /// <summary>Presses or releases a key or a button.</summary>
    internal void Change(int code, bool isDown) => Send((EvdevEventType.Key, code, isDown ? 1 : 0));

    public void Dispose() => _descriptor.Dispose();

    /// <summary><c>struct uinput_abs_setup</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct AxisSetup
    {
        internal ushort Axis;
        internal EvdevAbsInfo Range;
    }

    private void Declare(EvdevEventType type, byte request, int[] codes)
    {
        if (codes.Length == 0) return;
        Control(LinuxIoctl.IoW((byte)'U', 100, sizeof(int)), (int)type, "UI_SET_EVBIT");
        foreach (int code in codes) Control(LinuxIoctl.IoW((byte)'U', request, sizeof(int)), code, $"uinput ioctl {request}");
    }

    private void Control(uint request, int value, string name)
    {
        using FdLease lease = _descriptor.Borrow();
        LinuxIoctl.Invoke(lease.Fd, request, value).ThrowIfError(name);
    }

    private void Write(ReadOnlySpan<byte> bytes)
    {
        using FdLease lease = _descriptor.Borrow();
        Assert.AreEqual(bytes.Length, LinuxIO.Write(lease.Fd, bytes).ThrowIfError("write uinput"));
    }
}
