// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.LogService;

/// <summary>Cuts the texts of an entry, so that its JSON fits into one message of 64 KiB.</summary>
internal static class LogEntryLimits
{
    // Together with the names of the members, the numbers and the frame of the message, they stay below 64 KiB.
    private const int MaxNameBytes = 1_500;
    private const int MaxTextBytes = 60_000;

    internal static LogEntry Apply(LogEntry entry)
    {
        // A long text leaves half of the space for the exception, which can also use what a short one leaves.
        string text = JsonTextLimit.Cut(entry.Text, entry.Exception is null ? MaxTextBytes : MaxTextBytes / 2);
        return entry with
        {
            Component = JsonTextLimit.Cut(entry.Component, MaxNameBytes),
            Logger = JsonTextLimit.Cut(entry.Logger, MaxNameBytes),
            Text = text,
            Exception = entry.Exception is null ? null : JsonTextLimit.Cut(entry.Exception, MaxTextBytes - JsonTextLimit.GetBytes(text)),
        };
    }
}
