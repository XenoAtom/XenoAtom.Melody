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

    private const byte SetKey = 101, SetMovement = 102, SetAxis = 103, SetLight = 105;

    private readonly OwnedFd _descriptor;

    /// <summary>Plugs in a device with the vendor 1234 and the product 5678.</summary>
    internal UinputDevice(string name, int[] keys, int[]? movements = null, int[]? axes = null, int[]? lights = null)
    {
        SandboxMachine.Shell("modprobe uinput && modprobe evdev");
        OpenHow how = OpenHow.Create(OpenFlags.WriteOnly | OpenFlags.CloExec);
        _descriptor = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/uinput"u8, in how).ThrowIfError("open uinput");
        Declare(EvdevEventType.Key, SetKey, keys);
        Declare(EvdevEventType.Rel, SetMovement, movements ?? []);
        Declare(EvdevEventType.Abs, SetAxis, axes ?? []);
        Declare(EvdevEventType.Led, SetLight, lights ?? []);

        // struct uinput_user_dev: the name, the bus, the vendor, the product, the version, the effects, and the largest value of each axis. The smallest values and the rest stay 0.
        const int IdOffset = 80, MaximumOffset = IdOffset + (4 * sizeof(ushort)) + sizeof(int);
        byte[] description = new byte[MaximumOffset + (4 * 64 * sizeof(int))];
        Encoding.UTF8.GetBytes(name, description);
        BitConverter.TryWriteBytes(description.AsSpan(IdOffset), (ushort)6); // BUS_VIRTUAL
        BitConverter.TryWriteBytes(description.AsSpan(IdOffset + 2), (ushort)0x1234);
        BitConverter.TryWriteBytes(description.AsSpan(IdOffset + 4), (ushort)0x5678);
        foreach (int axis in axes ?? []) BitConverter.TryWriteBytes(description.AsSpan(MaximumOffset + (axis * sizeof(int))), AxisMaximum);
        Write(description);
        Control(LinuxIoctl.Io((byte)'U', 1), 0, "UI_DEV_CREATE");
    }

    /// <summary>Sends events as one packet.</summary>
    internal void Send(params ReadOnlySpan<(EvdevEventType Type, int Code, int Value)> events)
    {
        Span<KernelEvent> packet = new KernelEvent[events.Length + 1];
        for (int i = 0; i < events.Length; i++) packet[i] = new KernelEvent { Type = events[i].Type, Code = (ushort)events[i].Code, Value = events[i].Value };
        packet[^1] = new KernelEvent { Type = EvdevEventType.Syn };
        Write(MemoryMarshal.AsBytes(packet));
    }

    /// <summary>Presses or releases a key or a button.</summary>
    internal void Change(int code, bool isDown) => Send((EvdevEventType.Key, code, isDown ? 1 : 0));

    public void Dispose() => _descriptor.Dispose();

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
