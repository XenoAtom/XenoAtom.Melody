// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Melody.Input;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The power button of the machine, for a Stage 2 without a display.</summary>
internal static class PowerButton
{
    private static readonly TimeSpan s_interval = TimeSpan.FromMilliseconds(100);

    /// <summary>Waits until somebody presses the button.</summary>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns><see langword="false"/> after a cancellation.</returns>
    internal static async Task<bool> WaitAsync(CancellationToken cancellationToken)
    {
        using var input = new InputManager();
        List<MelodyInputEvent> events = [];
        using InputDevices? devices = LinuxRuntimeInfo.IsSupportedLinuxTarget ? new InputDevices(input, events) : null;
        while (!cancellationToken.IsCancellationRequested)
        {
            events.Clear();
            devices?.Poll();
            input.PollAll(events);
            if (events.Exists(static e => e is { Kind: MelodyInputEventKind.Key, Code: UsKeyMap.KeyPower, Transition: KeyTransition.Press })) return true;
            await Task.Delay(s_interval, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        return false;
    }
}
