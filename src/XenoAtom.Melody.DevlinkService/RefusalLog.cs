// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>Writes to the log that somebody without the key was refused. A stranger decides how often this happens, so a message counts all refusals since the one before.</summary>
/// <param name="log">The log of the service.</param>
internal sealed class RefusalLog(Logger log)
{
    private static readonly TimeSpan s_pause = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private long _last;
    private int _hidden;

    /// <summary>Counts a refusal. From any thread.</summary>
    /// <param name="address">Who was refused.</param>
    /// <param name="reason">Why, such as <c>has shown no key</c>.</param>
    internal void Add(EndPoint? address, string reason)
    {
        int hidden;
        lock (_gate)
        {
            if (_last != 0 && TimeProvider.System.GetElapsedTime(_last) < s_pause)
            {
                _hidden++;
                return;
            }
            _last = TimeProvider.System.GetTimestamp();
            hidden = _hidden;
            _hidden = 0;
        }
        log.Warn($"Refused a connection: {(address as IPEndPoint)?.Address.ToString() ?? "somebody"} {reason}.{(hidden > 0 ? $" {hidden} more were refused since the message before." : string.Empty)}");
    }
}
