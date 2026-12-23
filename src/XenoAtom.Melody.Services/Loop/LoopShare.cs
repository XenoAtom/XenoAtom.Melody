// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;

namespace XenoAtom.Melody.Services;

/// <summary>
/// What one caller can use of each turn of a <see cref="ServiceLoop"/>. All its connections read within it, one after the other, so a caller gets no more of the loop with many connections than with one.
/// </summary>
/// <remarks>Everything runs on the loop, except the constructor.</remarks>
internal sealed class LoopShare
{
    /// <summary>After so many packets, the others get their turn.</summary>
    private const int MaxPackets = 64;

    /// <summary>
    /// The same after 0.5 ms, because the caller chooses how much work a packet is. This is no delay and no timer: only a caller that sends faster than the service works reaches it, and it goes on at once
    /// when nobody else has something to do. It is the smallest time that costs such a caller less than 5 % of its calls (4 % here, 8 % with 0.25 ms). The others then wait for about as long.
    /// </summary>
    internal static readonly long MaxTime = Stopwatch.Frequency / 2000;

    // Those that go on in a later turn, in their order. One that is closed meanwhile stays in it and does nothing.
    private readonly Queue<PacketTransport> _waiting = new();

    // What was used in this turn, and the last connection that could read.
    private long _turn;
    private PacketTransport? _reader;
    private int _packetCount;
    private long _time;

    /// <summary>Creates a share. A connection without a caller has one for itself.</summary>
    /// <param name="loop">The loop that reads.</param>
    internal LoopShare(ServiceLoop loop)
    {
        ArgumentNullException.ThrowIfNull(loop);
        Loop = loop;
    }

    internal ServiceLoop Loop { get; }

    /// <summary>Gets whether connections wait for their turn. A connection that becomes readable goes behind them.</summary>
    internal bool HasWaiting => _waiting.Count > 0;

    /// <summary>Gets or sets whether the loop knows that connections wait. Only for <see cref="ServiceLoop"/>.</summary>
    internal bool IsListed { get; set; }

    /// <summary>
    /// Gets whether a connection can read a packet now. The callback that runs counts for this share then. A connection goes on as long as something is left, but one that begins goes behind those that wait:
    /// they would never read if another one always came first in a turn.
    /// </summary>
    internal bool TryUse(PacketTransport transport)
    {
        if (!HasRest(Loop.UseShare(this)) || (HasWaiting && _reader != transport)) return false;
        _reader = transport;
        return true;
    }

    /// <summary>Gets whether something is left in this turn.</summary>
    /// <param name="time">What the callback that runs has used, which is not counted yet.</param>
    internal bool HasRest(long time = 0)
    {
        if (_turn != Loop.Turn)
        {
            _turn = Loop.Turn;
            _reader = null;
            _packetCount = 0;
            _time = 0;
        }

        // The first read in any case: a quiet caller must not wait behind those that send too much because the system has given the processor to somebody else for a moment,
        // and code that always posts the next callback must not stop the reading for ever.
        return _reader is null || (_packetCount < (Loop.IsBehind ? 1 : MaxPackets) && _time + time < MaxTime);
    }

    /// <summary>Gets whether a packet was read in this turn. Only after <see cref="HasRest"/>.</summary>
    internal bool HasRead => _packetCount > 0;

    internal void CountPacket() => _packetCount++;

    internal void CountTime(long time) => _time += time;

    /// <summary>Lets a connection wait for its turn.</summary>
    internal void Enqueue(PacketTransport transport)
    {
        _waiting.Enqueue(transport);
        if (!IsListed) Loop.AddWaiting(this);
    }

    /// <summary>Lets the first one that waits read.</summary>
    internal void ReadNext()
    {
        Loop.UseShare(this);
        _reader = _waiting.Dequeue();
        _reader.OnTurn();
    }
}
