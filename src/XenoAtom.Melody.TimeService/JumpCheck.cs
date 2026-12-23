// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.TimeService;

/// <summary>
/// Decides whether a clock that is synchronized may jump. One answer is not enough, because this server can be the one that is wrong: a second answer has to give the same time.
/// </summary>
/// <param name="time">Its monotonic clock measures how long the other servers are silent.</param>
internal sealed class JumpCheck(TimeProvider time)
{
    /// <summary>Two answers agree when the times that they give for the same moment differ by at most this.</summary>
    internal static readonly TimeSpan MaxDifference = TimeSpan.FromSeconds(1);

    /// <summary>With several servers, how long the others have to be silent until a second answer of the same one is enough. A right server that is away for a moment then still counts.</summary>
    internal static readonly TimeSpan SilenceTime = TimeSpan.FromMinutes(5);

    private ClockAnswer _answer;
    private bool _isReported;

    /// <summary>Gets the server whose answer waits for a second one, or <see langword="null"/>.</summary>
    internal TimeServer? Server { get; private set; }

    /// <summary>Forgets the answer that waits: the clock is right, or it is another network.</summary>
    internal void Reset()
    {
        Server = null;
        _isReported = false;
    }

    /// <summary>Takes an answer with which the clock would jump. The servers are asked in turn, so all others were asked before the same one answers again, except for those that do not want to be asked.</summary>
    /// <param name="server">The server.</param>
    /// <param name="answer">Its answer.</param>
    /// <param name="schedule">Knows the other servers.</param>
    /// <param name="problem">What to tell a person, once: the answers do not agree.</param>
    /// <returns><see langword="true"/> if an earlier answer agrees.</returns>
    internal bool IsAllowed(TimeServer server, ClockAnswer answer, TimeSchedule schedule, out string? problem)
    {
        problem = null;
        if (Server is not null)
        {
            DateTimeOffset now = answer.GetNow(time);
            DateTimeOffset other = _answer.GetNow(time);

            // The first answer stays, so that the silence of the others is measured from there.
            if ((now - other).Duration() <= MaxDifference)
                return server != Server || schedule.ServerCount == 1 || (time.GetElapsedTime(_answer.Timestamp) >= SilenceTime && !schedule.IsAnyLeftAloneSince(_answer.Timestamp));

            if (!_isReported) problem = $"The clock stays as it is, because two answers do not agree: {server} says {TimeService.Format(now)}, and {Server} said {TimeService.Format(other)}.";
            _isReported = true;
        }
        Server = server;
        _answer = answer;
        return false;
    }
}
