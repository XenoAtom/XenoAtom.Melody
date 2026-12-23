// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>
/// A touchpad of 100 x 60 mm with 5 slots that is its own button, for the kernel. Its places are in mm. It needs root on Melody's kernel.
/// </summary>
/// <remarks>The test gives the time of each packet, 10 ms after the one before. So a touch is short or long however busy the machine is, and nobody waits for it.</remarks>
internal sealed class UinputTouchpad : IDisposable
{
    private const int UnitsPerMillimeter = 40;

    private readonly UinputDevice _device;
    private readonly SortedDictionary<int, (double X, double Y)> _fingers = [];
    private TimeSpan _time;
    private int _lastNumber;

    internal UinputTouchpad(string name)
    {
        var x = new EvdevAbsInfo { Maximum = 100 * UnitsPerMillimeter, Resolution = UnitsPerMillimeter };
        var y = new EvdevAbsInfo { Maximum = 60 * UnitsPerMillimeter, Resolution = UnitsPerMillimeter };
        _device = new UinputDevice(name, [Codes.ButtonLeft, Codes.Touch, Codes.ToolFinger, Codes.ToolDoubleTap], properties: [Codes.PropertyButtonPad], ranges:
        [
            (Codes.AbsX, x), (Codes.AbsY, y), (Codes.SlotX, x), (Codes.SlotY, y),
            (Codes.Slot, new EvdevAbsInfo { Maximum = 4 }), (Codes.SlotTouch, new EvdevAbsInfo { Maximum = 65535 }), (Codes.SlotTool, new EvdevAbsInfo { Maximum = Codes.Palm }),
        ]);
    }

    /// <summary>Begins 5 seconds ago, so that there is time for the packets: the kernel takes none of the future.</summary>
    internal void Begin() => _time = Stopwatch.GetElapsedTime(0) - TimeSpan.FromSeconds(5);

    internal void Wait(double milliseconds) => _time += TimeSpan.FromMilliseconds(milliseconds);

    internal void Touch(int finger, double x, double y)
    {
        _fingers[finger] = (x, y);
        Send([(EvdevEventType.Abs, Codes.Slot, finger), (EvdevEventType.Abs, Codes.SlotTouch, ++_lastNumber)]);
    }

    internal void Lift(int finger)
    {
        _fingers.Remove(finger);
        Send([(EvdevEventType.Abs, Codes.Slot, finger), (EvdevEventType.Abs, Codes.SlotTouch, -1)]);
    }

    /// <summary>Moves all fingers.</summary>
    internal void Slide(double x, double y, int count, double milliseconds = 10)
    {
        for (int i = 0; i < count; i++)
        {
            foreach (int finger in _fingers.Keys.ToArray()) _fingers[finger] = (_fingers[finger].X + x, _fingers[finger].Y + y);
            Send([], milliseconds);
        }
    }

    internal void Press() => Send([(EvdevEventType.Key, Codes.ButtonLeft, 1)]);

    internal void Release() => Send([(EvdevEventType.Key, Codes.ButtonLeft, 0)]);

    public void Dispose() => _device.Dispose();

    /// <summary>Sends events with the places of all fingers, as a driver does. The kernel leaves out what has not changed.</summary>
    private void Send((EvdevEventType Type, int Code, int Value)[] first, double milliseconds = 10)
    {
        Wait(milliseconds);
        List<(EvdevEventType, int, int)> packet = [.. first];
        foreach ((int finger, (double x, double y)) in _fingers)
        {
            packet.Add((EvdevEventType.Abs, Codes.Slot, finger));
            packet.Add((EvdevEventType.Abs, Codes.SlotX, (int)Math.Round(x * UnitsPerMillimeter)));
            packet.Add((EvdevEventType.Abs, Codes.SlotY, (int)Math.Round(y * UnitsPerMillimeter)));
        }

        packet.Add((EvdevEventType.Key, Codes.Touch, _fingers.Count > 0 ? 1 : 0));
        packet.Add((EvdevEventType.Key, Codes.ToolFinger, _fingers.Count == 1 ? 1 : 0));
        packet.Add((EvdevEventType.Key, Codes.ToolDoubleTap, _fingers.Count == 2 ? 1 : 0));
        _device.Send(_time, [.. packet]);
    }
}
