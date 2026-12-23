// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>Waits for what a test expects, and never for a time.</summary>
internal static class Waiting
{
    /// <summary>Waits until the service reads so many devices.</summary>
    internal static async Task<InputDevice[]> WaitForDevicesAsync(IInput input, int count)
    {
        InputDevice[] devices = [];
        await WaitUntilAsync(async () => (devices = await input.ListDevicesAsync()).Length == count);
        return devices;
    }

    internal static Task WaitUntilAsync(Func<bool> condition) => WaitUntilAsync(() => Task.FromResult(condition()));

    internal static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        using var limit = new CancellationTokenSource(EventReader.Timeout);
        while (!await condition()) await Task.Delay(1, limit.Token);
    }
}
