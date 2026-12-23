// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux.Devices;
using KernelEvent = XenoAtom.Melody.Linux.Devices.InputEvent;

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>A device as the kernel shows it: packets that wait, and the state of its keys and axes. The test uses it from its own thread.</summary>
internal sealed class FakeInputFile : IInputFile
{
    private readonly Lock _gate = new();
    private readonly List<KernelEvent> _waiting = [], _later = [];
    private readonly byte[] _down = new byte[Codes.KeyCount / 8];
    private readonly Dictionary<int, EvdevAbsInfo> _axes = [];
    private readonly Dictionary<int, int[]> _slots = [];
    private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _slot;
    private bool _isGone;

    internal FakeInputFile(int[]? keys = null, int[]? movements = null, int[]? axes = null, int[]? lights = null, int[]? properties = null)
    {
        Abilities = new DeviceAbilities(Mask(keys, _down.Length), Mask(movements, 8), Mask(axes, 8), Mask(lights, 8), Mask(properties, 8));
        foreach (int axis in axes ?? []) _axes[axis] = new EvdevAbsInfo { Minimum = 0, Maximum = 32767 };
    }

    public DeviceAbilities Abilities { get; }

    internal LinuxResult TakeResult { get; set; }

    internal bool IsTaken { get; private set; }

    internal bool IsDisposed { get; private set; }

    internal KeyModifiers Lights { get; set; }

    /// <summary>Gets or sets the time of the next packets in milliseconds.</summary>
    internal double Time { get; set; }

    /// <summary>Gets or sets what happens once, right after somebody has read the keys.</summary>
    internal Action? OnKeysRead { get; set; }

    /// <summary>Gets or sets whether the kernel tells the state of the keys.</summary>
    internal bool KnowsKeys { get; set; } = true;

    internal static FakeInputFile Keyboard() => new(keys: [.. Enumerable.Range(1, 128), 183], lights: [Codes.LightNumLock, Codes.LightCapsLock]);

    internal static FakeInputFile Mouse(params int[] wheels) => new(keys: [0x110, 0x111, 0x112, 0x113, 0x114], movements: [Codes.RelX, Codes.RelY, .. wheels]);

    internal static FakeInputFile Tablet() => new(keys: [0x110, 0x111, 0x112, Codes.Touch], axes: [Codes.AbsX, Codes.AbsY]);

    /// <summary>A touchpad of 100 x 60 mm that is its own button.</summary>
    /// <param name="slots">How many fingers it can follow, or 0 for one that gives only one place.</param>
    /// <param name="unitsPerMillimeter">How exact it is.</param>
    /// <param name="hasResolution">Whether it says so.</param>
    /// <param name="hasRightButton">Whether it has buttons beside the pad.</param>
    internal static FakeInputFile Touchpad(int slots = 5, int unitsPerMillimeter = 40, bool hasResolution = true, bool hasRightButton = false)
    {
        int[] keys = [Codes.ButtonLeft, Codes.Touch, Codes.ToolFinger, Codes.ToolDoubleTap, Codes.ToolTripleTap], places = slots > 0 ? [Codes.AbsX, Codes.SlotX, Codes.AbsY, Codes.SlotY] : [Codes.AbsX, Codes.AbsY];
        var file = new FakeInputFile(hasRightButton ? [.. keys, Codes.ButtonRight] : keys, axes: slots > 0 ? [.. places, Codes.Slot, Codes.SlotTouch, Codes.SlotTool] : places, properties: hasRightButton ? [] : [Codes.PropertyButtonPad]);
        foreach (int axis in places)
        {
            // The first unit is no zero, as on real ones.
            int size = (axis is Codes.AbsX or Codes.SlotX ? 100 : 60) * unitsPerMillimeter;
            file._axes[axis] = new EvdevAbsInfo { Minimum = 1000, Maximum = 1000 + size, Value = 1000, Resolution = hasResolution ? unitsPerMillimeter : 0 };
        }

        if (slots == 0) return file;
        file._axes[Codes.Slot] = new EvdevAbsInfo { Maximum = slots - 1 };
        foreach (int axis in new[] { Codes.SlotX, Codes.SlotY, Codes.SlotTool }) file._slots[axis] = new int[slots];
        file._slots[Codes.SlotTouch] = [.. Enumerable.Repeat(-1, slots)];
        return file;
    }

    /// <summary>Adds one packet, whose end follows by itself. As the kernel, it leaves out a place that has not changed, and tells a slot only with a change in another one than before.</summary>
    internal void Send(params ReadOnlySpan<(EvdevEventType Type, int Code, int Value)> packet) => Send(_waiting, packet);

    /// <summary>Changes the state now, but the packet can only be read when somebody has seen that nothing waits: a driver gives its values one after the other, and the kernel passes them on together.</summary>
    internal void SendLater(params ReadOnlySpan<(EvdevEventType Type, int Code, int Value)> packet) => Send(_later, packet);

    private void Send(List<KernelEvent> events, ReadOnlySpan<(EvdevEventType Type, int Code, int Value)> packet)
    {
        lock (_gate)
        {
            foreach ((EvdevEventType type, int code, int value) in packet)
            {
                int slot = _axes.GetValueOrDefault(Codes.Slot).Value;
                if (!SetState(type, code, value)) continue;
                if (slot != _axes.GetValueOrDefault(Codes.Slot).Value) Add(type, Codes.Slot, _slot);
                Add(type, code, value);
            }

            Add(EvdevEventType.Syn, Codes.SynReport, 0);
            _arrived.TrySetResult();
        }

        void Add(EvdevEventType type, int code, int value) =>
            events.Add(new KernelEvent { Seconds = (long)(Time / 1000), Microseconds = (long)(Time * 1000) % 1_000_000, Type = type, Code = (ushort)code, Value = value });
    }

    internal void Key(int code, int value) => Send((EvdevEventType.Key, code, value));

    internal void Press(int code)
    {
        Key(code, 1);
        Key(code, 0);
    }

    /// <summary>Changes the state, and loses the events, as the kernel does when nobody has read them for too long.</summary>
    internal void Lose(params ReadOnlySpan<(EvdevEventType Type, int Code, int Value)> changes)
    {
        lock (_gate)
        {
            foreach ((EvdevEventType type, int code, int value) in changes) SetState(type, code, value);
        }

        Send((EvdevEventType.Syn, Codes.SynDropped, 0));
    }

    internal void SetAxis(int axis, int minimum, int maximum, int value = 0) => _axes[axis] = new EvdevAbsInfo { Minimum = minimum, Maximum = maximum, Value = value };

    internal void Unplug()
    {
        lock (_gate)
        {
            _isGone = true;
            _arrived.TrySetResult();
        }
    }

    internal bool IsRead
    {
        get
        {
            lock (_gate) return _waiting.Count == 0;
        }
    }

    public LinuxResult Take()
    {
        IsTaken = TakeResult.IsSuccess;
        return TakeResult;
    }

    public async ValueTask WaitAsync(CancellationToken cancellationToken)
    {
        Task arrived;
        lock (_gate)
        {
            if (_waiting.Count == 0 && !_isGone && _arrived.Task.IsCompleted) _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
            arrived = _arrived.Task;
        }

        await arrived.WaitAsync(cancellationToken);
    }

    public LinuxResult<int> Read(Span<byte> events)
    {
        lock (_gate)
        {
            // As the kernel: what waits is lost with the device.
            if (_isGone) return LinuxError.NoSuchDevice;
            if (_waiting.Count == 0)
            {
                _waiting.AddRange(_later);
                _later.Clear();
                return LinuxError.TryAgain;
            }

            Span<KernelEvent> target = MemoryMarshal.Cast<byte, KernelEvent>(events);
            int count = Math.Min(target.Length, _waiting.Count);
            CollectionsMarshal.AsSpan(_waiting)[..count].CopyTo(target);
            _waiting.RemoveRange(0, count);
            return LinuxResult<int>.Success(count * Marshal.SizeOf<KernelEvent>());
        }
    }

    public LinuxResult ReadKeys(Span<byte> mask)
    {
        lock (_gate)
        {
            if (!KnowsKeys) return LinuxError.InvalidArgument;
            _down.CopyTo(mask);
            _waiting.RemoveAll(static value => value.Type == EvdevEventType.Key);
        }

        Action? onKeysRead = OnKeysRead;
        OnKeysRead = null;
        onKeysRead?.Invoke();
        return LinuxResult.Success;
    }

    public LinuxResult<EvdevAbsInfo> ReadAxis(int axis)
    {
        lock (_gate) return _axes.TryGetValue(axis, out EvdevAbsInfo info) ? LinuxResult<EvdevAbsInfo>.Success(info) : LinuxError.InvalidArgument;
    }

    public LinuxResult ReadSlots(int axis, Span<int> values)
    {
        lock (_gate)
        {
            if (!_slots.TryGetValue(axis, out int[]? slots)) return LinuxError.InvalidArgument;
            slots.CopyTo(values);
            return LinuxResult.Success;
        }
    }

    public KeyModifiers ReadLights() => Lights;

    public void SetLights(KeyModifiers locks) => Lights = locks;

    public void Dispose() => IsDisposed = true;

    /// <summary>Remembers a value.</summary>
    /// <returns><see langword="false"/> when the kernel does not tell it.</returns>
    private bool SetState(EvdevEventType type, int code, int value)
    {
        if (type == EvdevEventType.Key && value == 0) _down[code / 8] &= (byte)~(1 << (code % 8));
        else if (type == EvdevEventType.Key) _down[code / 8] |= (byte)(1 << (code % 8));
        if (type != EvdevEventType.Abs) return true;
        if (code == Codes.Slot)
        {
            _slot = value;
            return false;
        }

        if (_slots.TryGetValue(code, out int[]? slots))
        {
            if (slots[_slot] == value) return false;
            slots[_slot] = value;
            _axes[Codes.Slot] = _axes[Codes.Slot] with { Value = _slot };
        }
        else if (_axes.TryGetValue(code, out EvdevAbsInfo axis))
        {
            if (axis.Value == value) return false;
            _axes[code] = axis with { Value = value };
        }

        return true;
    }

    private static byte[] Mask(int[]? bits, int size)
    {
        byte[] mask = new byte[size];
        foreach (int bit in bits ?? []) mask[bit / 8] |= (byte)(1 << (bit % 8));
        return mask;
    }
}
