// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// The steps of a boot in the log. The last one before a failure tells where it happened. Never reuse a number.
/// </summary>
internal static class BootEvents
{
    internal static readonly LogEventId Starting = new(1, "Boot.Starting");
    internal static readonly LogEventId EarlySystemReady = new(2, "Boot.EarlySystemReady");
    // 3 was Boot.PreviousCrash.
    internal static readonly LogEventId DevicesReady = new(4, "Boot.DevicesReady");
    internal static readonly LogEventId RootEntered = new(5, "Boot.RootEntered");
    internal static readonly LogEventId StorageMounted = new(6, "Boot.StorageMounted");
    internal static readonly LogEventId SystemStarted = new(7, "Boot.SystemStarted");
    internal static readonly LogEventId SystemReady = new(8, "Boot.SystemReady");
    internal static readonly LogEventId SystemFailed = new(9, "Boot.SystemFailed");
    internal static readonly LogEventId ConsoleOpened = new(10, "Boot.ConsoleOpened");
    internal static readonly LogEventId Fatal = new(11, "Boot.Fatal");
    internal static readonly LogEventId TrialFailed = new(12, "Boot.TrialFailed");
    internal static readonly LogEventId SetupStarted = new(13, "Boot.SetupStarted");
    internal static readonly LogEventId RescueStarted = new(14, "Boot.RescueStarted");
}
