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
    private readonly List<KernelEvent> _waiting = [];
    private readonly byte[] _down = new byte[Codes.KeyCount / 8];
    private readonly Dictionary<int, EvdevAbsInfo> _axes = [];
    private TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    /// <summary>Gets or sets whether the kernel tells the state of the keys.</summary>
    internal bool KnowsKeys { get; set; } = true;

    internal static FakeInputFile Keyboard() => new(keys: [.. Enumerable.Range(1, 128), 183], lights: [Codes.LightNumLock, Codes.LightCapsLock]);

    internal static FakeInputFile Mouse(params int[] wheels) => new(keys: [0x110, 0x111, 0x112, 0x113, 0x114], movements: [Codes.RelX, Codes.RelY, .. wheels]);

    internal static FakeInputFile Tablet() => new(keys: [0x110, 0x111, 0x112, Codes.Touch], axes: [Codes.AbsX, Codes.AbsY]);

    /// <summary>Adds one packet, whose end follows by itself.</summary>
    internal void Send(params ReadOnlySpan<(EvdevEventType Type, int Code, int Value)> packet)
    {
        lock (_gate)
        {
            foreach ((EvdevEventType type, int code, int value) in packet)
            {
                SetState(type, code, value);
                _waiting.Add(new KernelEvent { Type = type, Code = (ushort)code, Value = value });
            }

            _waiting.Add(new KernelEvent { Type = EvdevEventType.Syn, Code = Codes.SynReport });
            _arrived.TrySetResult();
        }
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
            if (_waiting.Count == 0) return LinuxError.TryAgain;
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
            return LinuxResult.Success;
        }
    }

    public LinuxResult<EvdevAbsInfo> ReadAxis(int axis)
    {
        lock (_gate) return _axes.TryGetValue(axis, out EvdevAbsInfo info) ? LinuxResult<EvdevAbsInfo>.Success(info) : LinuxError.InvalidArgument;
    }

    public KeyModifiers ReadLights() => Lights;

    public void SetLights(KeyModifiers locks) => Lights = locks;

    public void Dispose() => IsDisposed = true;

    private void SetState(EvdevEventType type, int code, int value)
    {
        if (type == EvdevEventType.Key && value == 0) _down[code / 8] &= (byte)~(1 << (code % 8));
        else if (type == EvdevEventType.Key) _down[code / 8] |= (byte)(1 << (code % 8));
        else if (type == EvdevEventType.Abs && _axes.TryGetValue(code, out EvdevAbsInfo axis)) _axes[code] = axis with { Value = value };
    }

    private static byte[] Mask(int[]? bits, int size)
    {
        byte[] mask = new byte[size];
        foreach (int bit in bits ?? []) mask[bit / 8] |= (byte)(1 << (bit % 8));
        return mask;
    }
}
