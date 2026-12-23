// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using KernelEvent = XenoAtom.Melody.Linux.Devices.InputEvent;

namespace XenoAtom.Melody.InputService;

/// <summary>A file <c>/dev/input/event*</c>.</summary>
internal sealed class EvdevFile : IInputFile
{
    private readonly ServiceLoop _loop;
    private readonly OwnedFd _descriptor;
    private LoopWatch? _watch;

    private EvdevFile(ServiceLoop loop, OwnedFd descriptor)
    {
        _loop = loop;
        _descriptor = descriptor;
        Abilities = new DeviceAbilities(ReadMask(EvdevEventType.Key, Codes.KeyCount / 8), ReadMask(EvdevEventType.Rel, 8), ReadMask(EvdevEventType.Abs, 8), ReadMask(EvdevEventType.Led, 8), ReadProperties());
    }

    public DeviceAbilities Abilities { get; }

    /// <summary>Opens a device to read its events and to set its lights.</summary>
    /// <param name="loop">The loop of the service.</param>
    /// <param name="file">The file in <c>/dev</c>.</param>
    internal static LinuxResult<IInputFile> Open(ServiceLoop loop, string file)
    {
        OpenHow how = OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.NonBlocking | OpenFlags.CloExec | OpenFlags.NoFollow, resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes($"/dev/{file}"), in how);
        if (opened.IsError) return opened.Error;

        // How long a finger touches a touchpad must not depend on somebody who sets the time of the machine.
        LinuxResult hasClock;
        using (FdLease lease = opened.Value.Borrow()) hasClock = Evdev.SetClock(lease.Fd, ClockId.Monotonic);
        if (hasClock.IsSuccess) return LinuxResult<IInputFile>.Success(new EvdevFile(loop, opened.Value));
        opened.Value.Dispose();
        return hasClock.Error;
    }

    public LinuxResult Take()
    {
        using FdLease lease = _descriptor.Borrow();
        return Evdev.Grab(lease.Fd, grab: true);
    }

    public async ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        _watch ??= _loop.Watch(_descriptor);
        await _watch.WaitAsync(EpollEvents.In, cancellationToken);
    }

    public LinuxResult<int> Read(Span<byte> events)
    {
        using FdLease lease = _descriptor.Borrow();
        return LinuxIO.Read(lease.Fd, events);
    }

    public LinuxResult ReadKeys(Span<byte> mask)
    {
        using FdLease lease = _descriptor.Borrow();
        LinuxResult<int> read = Evdev.GetKeyState(lease.Fd, mask);
        return read.IsError ? read.Error : LinuxResult.Success;
    }

    public LinuxResult<EvdevAbsInfo> ReadAxis(int axis)
    {
        using FdLease lease = _descriptor.Borrow();
        return Evdev.GetAbsInfo(lease.Fd, (byte)axis);
    }

    public LinuxResult ReadSlots(int axis, Span<int> values)
    {
        using FdLease lease = _descriptor.Borrow();
        return Evdev.GetSlots(lease.Fd, (byte)axis, values);
    }

    public KeyModifiers ReadLights()
    {
        Span<byte> mask = stackalloc byte[8];
        mask.Clear();
        using FdLease lease = _descriptor.Borrow();
        if (Evdev.GetLedState(lease.Fd, mask).IsError) return KeyModifiers.None;
        return (Codes.Has(mask, Codes.LightCapsLock) ? KeyModifiers.CapsLock : 0) | (Codes.Has(mask, Codes.LightNumLock) ? KeyModifiers.NumLock : 0);
    }

    public void SetLights(KeyModifiers locks)
    {
        // The kernel ignores a light that the device does not have.
        ReadOnlySpan<KernelEvent> events =
        [
            new() { Type = EvdevEventType.Led, Code = Codes.LightCapsLock, Value = (locks & KeyModifiers.CapsLock) != 0 ? 1 : 0 },
            new() { Type = EvdevEventType.Led, Code = Codes.LightNumLock, Value = (locks & KeyModifiers.NumLock) != 0 ? 1 : 0 },
            new() { Type = EvdevEventType.Syn, Code = Codes.SynReport },
        ];

        // It only fails for a device that is gone, which the next read also tells.
        using FdLease lease = _descriptor.Borrow();
        _ = LinuxIO.Write(lease.Fd, MemoryMarshal.AsBytes(events));
    }

    public void Dispose()
    {
        _watch?.Dispose();
        _descriptor.Dispose();
    }

    /// <summary>Reads what the device has of one type. A device that is gone has nothing, so it is not used.</summary>
    private byte[] ReadMask(EvdevEventType type, int size)
    {
        byte[] mask = new byte[size];
        using FdLease lease = _descriptor.Borrow();
        _ = Evdev.GetEventBits(lease.Fd, type, mask);
        return mask;
    }

    private byte[] ReadProperties()
    {
        byte[] mask = new byte[8];
        using FdLease lease = _descriptor.Borrow();
        _ = Evdev.GetProperties(lease.Fd, mask);
        return mask;
    }
}
