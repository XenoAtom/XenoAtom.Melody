// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace XenoAtom.Melody.TimeService;

/// <summary>What a server has answered: the right time at one moment of the monotonic clock. So it stays right when somebody sets the clock of the machine meanwhile.</summary>
/// <param name="Time">The right time at that moment.</param>
/// <param name="Timestamp">The moment, from <see cref="TimeProvider.GetTimestamp"/>.</param>
/// <param name="RoundTrip">How long the question and the answer were on their way. The time is wrong by at most half of it, if the server is right.</param>
internal readonly record struct ClockAnswer(DateTimeOffset Time, long Timestamp, TimeSpan RoundTrip)
{
    /// <summary>Gets the right time now.</summary>
    internal DateTimeOffset GetNow(TimeProvider time) => Time + time.GetElapsedTime(Timestamp);
}

/// <summary>
/// One round of questions to one server. It drops the packets that are not an answer to them, refuses the answers that cannot be used, and keeps the one with the shortest way.
/// </summary>
/// <param name="time">Its monotonic clock measures the way.</param>
/// <param name="earliest">No answer can be before this time: the build of the image.</param>
internal sealed class ClockFilter(TimeProvider time, DateTimeOffset earliest)
{
    internal const int QuestionCount = 4;

    /// <summary>Somebody who sends more than this only wants to keep the service busy.</summary>
    internal const int MaxPacketCount = 64;

    private static readonly TimeSpan s_maxRoundTrip = TimeSpan.FromSeconds(1);

    private readonly Dictionary<ulong, long> _questions = [];
    private int _questionCount;
    private int _packetCount;

    /// <summary>Gets the answer to use, or <see langword="null"/> if there is none so far.</summary>
    internal ClockAnswer? Best { get; private set; }

    /// <summary>Gets why the last answer was refused, or <see langword="null"/>.</summary>
    internal string? Problem { get; private set; }

    /// <summary>Gets whether the server does not want to be asked.</summary>
    internal bool IsRefusal { get; private set; }

    /// <summary>Gets whether there is nothing more to wait for.</summary>
    internal bool IsOver => IsRefusal || _packetCount >= MaxPacketCount || (_questionCount == QuestionCount && _questions.Count == 0);

    /// <summary>Creates the next question, which has to leave at once.</summary>
    internal byte[] CreateQuestion()
    {
        ulong random = BinaryPrimitives.ReadUInt64BigEndian(RandomNumberGenerator.GetBytes(sizeof(ulong)));
        byte[] question = SntpMessage.CreateQuestion(random);
        _questionCount++;
        _questions[random] = time.GetTimestamp();
        return question;
    }

    /// <summary>Reads a packet that has just arrived. Everybody can have sent it.</summary>
    internal void Read(ReadOnlySpan<byte> packet)
    {
        long now = time.GetTimestamp();
        _packetCount++;

        // Only the server knows the number. Each one counts once, so a copy of an answer is dropped too.
        if (!SntpMessage.TryRead(packet, out SntpMessage message) || message.Mode != SntpMessage.ServerMode || !_questions.Remove(message.OriginTime, out long sent)) return;

        if (message.IsRefusal)
        {
            IsRefusal = true;
            return;
        }
        if (message.Stratum is 0 or > SntpMessage.MaxStratum || message.LeapIndicator == SntpMessage.UnknownTime || message.TransmitTime == 0)
        {
            Problem = "it does not know the time itself";
            return;
        }

        // The answer left the server somewhere between the two moments. What the server says of its own time only makes this more exact, and only when it is possible.
        TimeSpan roundTrip = time.GetElapsedTime(sent, now);
        TimeSpan serverTime = message.GetServerTime();
        if (serverTime > TimeSpan.Zero && serverTime <= roundTrip) roundTrip -= serverTime;
        if (roundTrip > s_maxRoundTrip)
        {
            Problem = "its answers take longer than a second";
            return;
        }

        DateTimeOffset transmitted = SntpMessage.ToTime(message.TransmitTime, earliest);
        if (transmitted < earliest)
        {
            Problem = "its time is before the build of this Melody";
            return;
        }
        if (Best is null || roundTrip < Best.Value.RoundTrip) Best = new ClockAnswer(transmitted + roundTrip / 2, now, roundTrip);
    }
}
