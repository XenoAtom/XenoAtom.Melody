// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Linux;
using XenoAtom.Linux.Devices;
using XenoAtom.Linux.IO;

namespace XenoAtom.Melody.Input;

/// <summary>
/// Kind of normalized input event emitted by <see cref="EvdevReader"/> on <c>SYN_REPORT</c>.
/// </summary>
public enum MelodyInputEventKind
{
    /// <summary>Keyboard key press, release, or auto-repeat.</summary>
    Key = 0,

    /// <summary>Pointer button press or release.</summary>
    PointerButton = 1,

    /// <summary>Absolute pointer movement normalized to display pixel coordinates.</summary>
    PointerMoveAbsolute = 2,

    /// <summary>Relative pointer movement delta.</summary>
    PointerMoveRelative = 3,

    /// <summary>Scroll wheel delta.</summary>
    PointerWheel = 4,

    /// <summary><c>SYN_DROPPED</c> occurred and device state was resynchronized.</summary>
    SyncDropped = 5,

    /// <summary>Underlying input device was unplugged or closed.</summary>
    DeviceDisconnected = 6,
}

/// <summary>
/// Key or button transition state from Linux <c>EV_KEY</c> (<c>0 = Release, 1 = Press, 2 = Repeat</c>).
/// </summary>
public enum KeyTransition
{
    /// <summary>Key or button released (<c>0</c>).</summary>
    Release = 0,

    /// <summary>Key or button pressed (<c>1</c>).</summary>
    Press = 1,

    /// <summary>Key auto-repeat (<c>2</c>).</summary>
    Repeat = 2,
}

/// <summary>
/// Normalized Melody input event emitted after <c>SYN_REPORT</c> framing.
/// </summary>
public readonly record struct MelodyInputEvent(
    MelodyInputEventKind Kind,
    ushort Code,
    KeyTransition Transition,
    KeyModifiers Modifiers,
    char? Character,
    int X,
    int Y,
    long TimestampMicroseconds);

/// <summary>
/// Reads and decodes Linux <c>evdev</c> (<c>struct input_event</c>) streams with partial-read buffering,
/// <c>SYN_REPORT</c> frame aggregation, <c>SYN_DROPPED</c> resynchronization, key/modifier/repeat tracking,
/// US QWERTY character mapping, <c>EVIOCGABS</c> absolute axis scaling (for QEMU <c>virtio-tablet-pci</c>),
/// and clean key-release handling on unplug.
/// </summary>
public sealed class EvdevReader : IDisposable
{
    /// <summary><c>SYN_REPORT</c> code (0).</summary>
    public const ushort SynReport = 0;

    /// <summary><c>SYN_DROPPED</c> code (3).</summary>
    public const ushort SynDropped = 3;

    /// <summary><c>REL_X</c> code (0).</summary>
    public const ushort RelX = 0;

    /// <summary><c>REL_Y</c> code (1).</summary>
    public const ushort RelY = 1;

    /// <summary><c>REL_WHEEL</c> code (8).</summary>
    public const ushort RelWheel = 8;

    /// <summary><c>ABS_X</c> code (0).</summary>
    public const byte AbsX = 0;

    /// <summary><c>ABS_Y</c> code (1).</summary>
    public const byte AbsY = 1;

    private static readonly int InputEventSize = Marshal.SizeOf<InputEvent>();

    private readonly OwnedFd? _deviceFd;
    private readonly byte[] _partialBuffer = new byte[24];
    private int _partialCount;
    private readonly HashSet<ushort> _pressedKeys = [];
    private readonly List<InputEvent> _pendingFrame = [];
    private KeyModifiers _modifiers;
    private bool _droppingUntilNextSyn;
    private bool _hasAbsX;
    private bool _hasAbsY;
    private EvdevAbsInfo _absXInfo;
    private EvdevAbsInfo _absYInfo;
    private int _lastRawAbsX;
    private int _lastRawAbsY;
    private int _displayWidth;
    private int _displayHeight;
    private int _disposed;

    /// <summary>
    /// Initializes a new <see cref="EvdevReader"/> for a display resolution (optionally backed by a Linux evdev FD).
    /// </summary>
    /// <param name="deviceId">Diagnostic device identifier (for example <c>/dev/input/event0</c>).</param>
    /// <param name="displayWidth">Active display width in pixels (must be &gt;= 1).</param>
    /// <param name="displayHeight">Active display height in pixels (must be &gt;= 1).</param>
    /// <param name="deviceFd">Optional open Linux evdev descriptor.</param>
    public EvdevReader(string deviceId, int displayWidth = 1280, int displayHeight = 720, OwnedFd? deviceFd = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(displayWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(displayHeight);

        DeviceId = deviceId;
        _displayWidth = displayWidth;
        _displayHeight = displayHeight;
        _deviceFd = deviceFd;

        if (_deviceFd is not null && LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            QueryAbsAxisBounds();
        }
    }

    /// <summary>Gets the diagnostic device identifier.</summary>
    public string DeviceId { get; }

    /// <summary>Gets the currently active keyboard modifiers.</summary>
    public KeyModifiers Modifiers => _modifiers;

    /// <summary>Gets a value indicating whether the reader is currently skipping events after <c>SYN_DROPPED</c>.</summary>
    public bool IsWaitingForResync => _droppingUntilNextSyn;

    /// <summary>Gets the active display width used for absolute pointer normalization.</summary>
    public int DisplayWidth => _displayWidth;

    /// <summary>Gets the active display height used for absolute pointer normalization.</summary>
    public int DisplayHeight => _displayHeight;

    /// <summary>Updates the target display dimensions used for absolute axis scaling.</summary>
    public void SetDisplaySize(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        _displayWidth = width;
        _displayHeight = height;
    }

    /// <summary>
    /// Explicitly configures absolute axis bounds (<c>ABS_X</c> and <c>ABS_Y</c>),
    /// matching <c>EVIOCGABS</c> metadata (for example QEMU <c>virtio-tablet-pci</c> <c>0..32767</c>).
    /// </summary>
    public void ConfigureAbsoluteAxes(EvdevAbsInfo absX, EvdevAbsInfo absY)
    {
        _absXInfo = absX;
        _absYInfo = absY;
        _hasAbsX = true;
        _hasAbsY = true;
        _lastRawAbsX = absX.Value;
        _lastRawAbsY = absY.Value;
    }

    /// <summary>
    /// Queries <c>EVIOCGABS(ABS_X)</c> and <c>EVIOCGABS(ABS_Y)</c> from the backing Linux device descriptor.
    /// </summary>
    public void QueryAbsAxisBounds()
    {
        if (_deviceFd is null || !LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return;
        }

        using FdLease lease = _deviceFd.Borrow();
        if (Evdev.GetAbsInfo(lease.Fd, AbsX).TryGetValue(out EvdevAbsInfo xInfo))
        {
            _absXInfo = xInfo;
            _hasAbsX = true;
            _lastRawAbsX = xInfo.Value;
        }

        if (Evdev.GetAbsInfo(lease.Fd, AbsY).TryGetValue(out EvdevAbsInfo yInfo))
        {
            _absYInfo = yInfo;
            _hasAbsY = true;
            _lastRawAbsY = yInfo.Value;
        }
    }

    /// <summary>
    /// Scales a raw <c>evdev</c> absolute axis coordinate from <c>[min..max]</c> into <c>[0..pixelExtent - 1]</c>
    /// using overflow-safe 64-bit integer arithmetic.
    /// </summary>
    public static int NormalizeAbsoluteAxis(int rawValue, int minimum, int maximum, int pixelExtent)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pixelExtent);
        if (pixelExtent == 1 || maximum <= minimum)
        {
            return 0;
        }

        long clamped = Math.Clamp((long)rawValue, minimum, maximum);
        long range = (long)maximum - minimum;
        long numerator = (clamped - minimum) * (pixelExtent - 1L);
        return (int)((numerator + (range / 2)) / range);
    }

    /// <summary>
    /// Reads available non-blocking bytes from the backing Linux evdev descriptor and appends normalized
    /// events into <paramref name="output"/>. Handles <c>ENODEV</c> unplug by releasing stuck keys.
    /// </summary>
    /// <param name="output">List receiving decoded <see cref="MelodyInputEvent"/>s.</param>
    /// <returns><see langword="false"/> if the device was unplugged or encountered a fatal error; otherwise <see langword="true"/>.</returns>
    public bool PollLinuxDevice(List<MelodyInputEvent> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (_deviceFd is null || !LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return false;
        }

        Span<byte> buf = stackalloc byte[InputEventSize * 32];
        using FdLease lease = _deviceFd.Borrow();

        while (true)
        {
            var res = LinuxIO.Read(lease.Fd, buf);
            if (res.IsError)
            {
                if (res.Error == LinuxError.TryAgain || res.Error == LinuxError.Interrupted)
                {
                    return true;
                }

                HandleDisconnect(output);
                return false;
            }

            if (res.Value == 0)
            {
                HandleDisconnect(output);
                return false;
            }

            ProcessRawBytes(buf.Slice(0, res.Value), output);
        }
    }

    /// <summary>
    /// Feeds raw <c>struct input_event</c> bytes (supporting arbitrary partial-read chunk boundaries)
    /// and appends all completed <c>SYN_REPORT</c> frame events into <paramref name="output"/>.
    /// </summary>
    public void ProcessRawBytes(ReadOnlySpan<byte> rawBytes, List<MelodyInputEvent> output)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(output);
        int offset = 0;

        while (offset < rawBytes.Length)
        {
            if (_partialCount > 0)
            {
                int needed = InputEventSize - _partialCount;
                int take = Math.Min(needed, rawBytes.Length - offset);
                rawBytes.Slice(offset, take).CopyTo(_partialBuffer.AsSpan(_partialCount));
                _partialCount += take;
                offset += take;

                if (_partialCount == InputEventSize)
                {
                    InputEvent ev = MemoryMarshal.Read<InputEvent>(_partialBuffer);
                    _partialCount = 0;
                    ProcessEvent(in ev, output);
                }
            }
            else if (rawBytes.Length - offset >= InputEventSize)
            {
                InputEvent ev = MemoryMarshal.Read<InputEvent>(rawBytes.Slice(offset, InputEventSize));
                offset += InputEventSize;
                ProcessEvent(in ev, output);
            }
            else
            {
                int rem = rawBytes.Length - offset;
                rawBytes.Slice(offset, rem).CopyTo(_partialBuffer);
                _partialCount = rem;
                offset += rem;
            }
        }
    }

    /// <summary>
    /// Processes a single Linux <see cref="InputEvent"/>, buffering events until <c>SYN_REPORT</c>
    /// and handling <c>SYN_DROPPED</c> resync cleanly.
    /// </summary>
    public void ProcessEvent(in InputEvent ev, List<MelodyInputEvent> output)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(output);
        long timestampUs = unchecked((ev.Seconds * 1_000_000L) + ev.Microseconds);

        if (ev.Type == EvdevEventType.Syn)
        {
            if (ev.Code == SynDropped)
            {
                _pendingFrame.Clear();
                _droppingUntilNextSyn = true;
                output.Add(new MelodyInputEvent(
                    MelodyInputEventKind.SyncDropped,
                    SynDropped,
                    KeyTransition.Release,
                    _modifiers,
                    null,
                    0,
                    0,
                    timestampUs));
                return;
            }

            if (ev.Code == SynReport)
            {
                if (_droppingUntilNextSyn)
                {
                    _droppingUntilNextSyn = false;
                    _pendingFrame.Clear();
                    Resynchronize(output);
                    return;
                }

                FlushPendingFrame(timestampUs, output);
                return;
            }

            return;
        }

        if (_droppingUntilNextSyn)
        {
            return;
        }

        if (_pendingFrame.Count >= 4096)
        {
            _pendingFrame.Clear();
            _droppingUntilNextSyn = true;
            output.Add(new MelodyInputEvent(MelodyInputEventKind.SyncDropped, SynDropped, KeyTransition.Release,
                _modifiers, null, 0, 0, timestampUs));
            return;
        }
        _pendingFrame.Add(ev);
    }

    /// <summary>
    /// Handles device disconnect/unplug by clearing partial buffers, synthesizing key-up events for
    /// all currently pressed keys/buttons so no keys remain stuck, and emitting <see cref="MelodyInputEventKind.DeviceDisconnected"/>.
    /// </summary>
    public void HandleDisconnect(List<MelodyInputEvent> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _partialCount = 0;
        _pendingFrame.Clear();
        _droppingUntilNextSyn = false;

        ReleasePressedKeys(output);
        _modifiers = KeyModifiers.None;
        output.Add(new MelodyInputEvent(MelodyInputEventKind.DeviceDisconnected, 0, KeyTransition.Release, _modifiers, null, 0, 0, 0));
    }

    private void ReleasePressedKeys(List<MelodyInputEvent> output)
    {
        if (_pressedKeys.Count > 0)
        {
            ushort[] stuck = [.. _pressedKeys];
            _pressedKeys.Clear();
            foreach (ushort code in stuck)
            {
                UpdateModifiers(code, KeyTransition.Release);
                MelodyInputEventKind kind = UsKeyMap.IsPointerButton(code)
                    ? MelodyInputEventKind.PointerButton
                    : MelodyInputEventKind.Key;
                output.Add(new MelodyInputEvent(kind, code, KeyTransition.Release, _modifiers, null, 0, 0, 0));
            }
        }

        _modifiers &= KeyModifiers.CapsLock;
    }

    private unsafe void Resynchronize(List<MelodyInputEvent> output)
    {
        ReleasePressedKeys(output);
        QueryAbsAxisBounds();
        if (_deviceFd is null || !LinuxRuntimeInfo.IsSupportedLinuxTarget) return;
        using var lease = _deviceFd.Borrow();
        Span<byte> keys = stackalloc byte[96]; // KEY_CNT = 768.
        keys.Clear();
        fixed (byte* pointer = keys)
        {
            var result = LinuxIoctl.Invoke(lease.Fd, LinuxIoctl.IoR((byte)'E', 0x18, (uint)keys.Length), (nint)pointer);
            if (result.IsSuccess)
            {
                for (ushort code = 0; code < keys.Length * 8; code++)
                {
                    if ((keys[code / 8] & (1 << (code % 8))) == 0) continue;
                    _pressedKeys.Add(code);
                    if (code != UsKeyMap.KeyCapsLock) UpdateModifiers(code, KeyTransition.Press);
                    output.Add(new MelodyInputEvent(UsKeyMap.IsPointerButton(code) ? MelodyInputEventKind.PointerButton : MelodyInputEventKind.Key,
                        code, KeyTransition.Press, _modifiers, null, 0, 0, 0));
                }
            }
        }
        if (LinuxIoctl.InvokeRead(lease.Fd, LinuxIoctl.IoR<uint>((byte)'E', 0x19), out uint leds).IsSuccess)
            _modifiers = (_modifiers & ~KeyModifiers.CapsLock) | ((leds & 2) != 0 ? KeyModifiers.CapsLock : KeyModifiers.None);
    }

    private void FlushPendingFrame(long timestampUs, List<MelodyInputEvent> output)
    {
        bool absMoved = false;
        long relX = 0;
        long relY = 0;
        long wheel = 0;

        for (int i = 0; i < _pendingFrame.Count; i++)
        {
            InputEvent ev = _pendingFrame[i];
            switch (ev.Type)
            {
                case EvdevEventType.Key:
                    if (ev.Value is < 0 or > 2)
                    {
                        break;
                    }

                    var transition = (KeyTransition)ev.Value;
                    if (transition == KeyTransition.Press)
                    {
                        if (!_pressedKeys.Add(ev.Code)) break;
                    }
                    else if (transition == KeyTransition.Release)
                    {
                        _pressedKeys.Remove(ev.Code);
                    }
                    else if (!_pressedKeys.Contains(ev.Code)) break;

                    UpdateModifiers(ev.Code, transition);

                    if (UsKeyMap.IsPointerButton(ev.Code))
                    {
                        output.Add(new MelodyInputEvent(
                            MelodyInputEventKind.PointerButton,
                            ev.Code,
                            transition,
                            _modifiers,
                            null,
                            NormalizeX(_lastRawAbsX),
                            NormalizeY(_lastRawAbsY),
                            timestampUs));
                    }
                    else
                    {
                        char? mapped = null;
                        if (transition is KeyTransition.Press or KeyTransition.Repeat &&
                            UsKeyMap.TryMapToChar(ev.Code, _modifiers, out char ch))
                        {
                            mapped = ch;
                        }

                        output.Add(new MelodyInputEvent(
                            MelodyInputEventKind.Key,
                            ev.Code,
                            transition,
                            _modifiers,
                            mapped,
                            0,
                            0,
                            timestampUs));
                    }

                    break;

                case EvdevEventType.Abs:
                    if (ev.Code == AbsX)
                    {
                        _lastRawAbsX = ev.Value;
                        absMoved = true;
                    }
                    else if (ev.Code == AbsY)
                    {
                        _lastRawAbsY = ev.Value;
                        absMoved = true;
                    }

                    break;

                case EvdevEventType.Rel:
                    if (ev.Code == RelX)
                    {
                        relX += ev.Value;
                    }
                    else if (ev.Code == RelY)
                    {
                        relY += ev.Value;
                    }
                    else if (ev.Code == RelWheel)
                    {
                        wheel += ev.Value;
                    }

                    break;
            }
        }

        _pendingFrame.Clear();

        if (absMoved)
        {
            output.Add(new MelodyInputEvent(
                MelodyInputEventKind.PointerMoveAbsolute,
                0,
                KeyTransition.Release,
                _modifiers,
                null,
                NormalizeX(_lastRawAbsX),
                NormalizeY(_lastRawAbsY),
                timestampUs));
        }

        if (relX != 0 || relY != 0)
        {
            output.Add(new MelodyInputEvent(
                MelodyInputEventKind.PointerMoveRelative,
                0,
                KeyTransition.Release,
                _modifiers,
                null,
                (int)Math.Clamp(relX, int.MinValue, int.MaxValue),
                (int)Math.Clamp(relY, int.MinValue, int.MaxValue),
                timestampUs));
        }

        if (wheel != 0)
        {
            output.Add(new MelodyInputEvent(
                MelodyInputEventKind.PointerWheel,
                RelWheel,
                KeyTransition.Release,
                _modifiers,
                null,
                0,
                (int)Math.Clamp(wheel, int.MinValue, int.MaxValue),
                timestampUs));
        }
    }

    private int NormalizeX(int rawX) => _hasAbsX
        ? NormalizeAbsoluteAxis(rawX, _absXInfo.Minimum, _absXInfo.Maximum, _displayWidth)
        : Math.Clamp(rawX, 0, Math.Max(0, _displayWidth - 1));

    private int NormalizeY(int rawY) => _hasAbsY
        ? NormalizeAbsoluteAxis(rawY, _absYInfo.Minimum, _absYInfo.Maximum, _displayHeight)
        : Math.Clamp(rawY, 0, Math.Max(0, _displayHeight - 1));

    private void UpdateModifiers(ushort code, KeyTransition transition)
    {
        if (code == UsKeyMap.KeyCapsLock)
        {
            if (transition == KeyTransition.Press)
            {
                _modifiers ^= KeyModifiers.CapsLock;
            }

            return;
        }

        KeyModifiers bit = code switch
        {
            UsKeyMap.KeyLeftShift => KeyModifiers.LeftShift,
            UsKeyMap.KeyRightShift => KeyModifiers.RightShift,
            UsKeyMap.KeyLeftCtrl => KeyModifiers.LeftCtrl,
            UsKeyMap.KeyRightCtrl => KeyModifiers.RightCtrl,
            UsKeyMap.KeyLeftAlt => KeyModifiers.LeftAlt,
            UsKeyMap.KeyRightAlt => KeyModifiers.RightAlt,
            UsKeyMap.KeyLeftMeta => KeyModifiers.LeftMeta,
            UsKeyMap.KeyRightMeta => KeyModifiers.RightMeta,
            _ => KeyModifiers.None,
        };

        if (bit == KeyModifiers.None)
        {
            return;
        }

        if (transition == KeyTransition.Release)
        {
            _modifiers &= ~bit;
        }
        else
        {
            _modifiers |= bit;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _deviceFd?.Dispose();
    }
}
