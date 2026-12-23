// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Devices;

namespace XenoAtom.Melody.InputService;

/// <summary>The open file of a device. It is <see cref="EvdevFile"/>, and a test without a kernel has its own.</summary>
internal interface IInputFile : IDisposable
{
    DeviceAbilities Abilities { get; }

    /// <summary>Takes the device, so that nobody else gets its events until the file is closed.</summary>
    LinuxResult Take();

    /// <summary>Waits on the loop until there is something to read, or the device is gone.</summary>
    ValueTask WaitAsync(CancellationToken cancellationToken);

    /// <summary>Reads whole events of 24 bytes. It does not wait.</summary>
    LinuxResult<int> Read(Span<byte> events);

    /// <summary>Reads the mask of the keys and buttons that are down now. The changes of keys that wait to be read are dropped, because they are in it.</summary>
    LinuxResult ReadKeys(Span<byte> mask);

    LinuxResult<EvdevAbsInfo> ReadAxis(int axis);

    /// <summary>Reads a value of all slots, such as <see cref="Codes.SlotX"/>. The first one is that of slot 0.</summary>
    LinuxResult ReadSlots(int axis, Span<int> values);

    /// <summary>Reads which locks the lights show.</summary>
    KeyModifiers ReadLights();

    /// <summary>Shows the locks with the lights that the device has.</summary>
    void SetLights(KeyModifiers locks);
}
