// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Logging;

namespace XenoAtom.Melody.Runtime;

/// <summary>What PID 1 and Stage 2 tell each other.</summary>
public enum SystemMessageKind
{
    /// <summary>Stage 2 works. It says so every few seconds.</summary>
    Alive,

    /// <summary>Stage 2 and its required services have worked for a while, so PID 1 confirms the generation in the message.</summary>
    Ready,

    /// <summary>Stage 2 has stopped everything. PID 1 starts the generation in the message. Without one, it chooses again as at the start of the machine: the disk is prepared, or somebody ends the rescue mode.</summary>
    Restart,

    /// <summary>From Stage 2: it has stopped everything, and the machine can restart. From PID 1: the machine restarts, so Stage 2 has to end.</summary>
    Reboot,

    /// <summary>From Stage 2: it has stopped everything, and the machine can be switched off. From PID 1: the machine is switched off, so Stage 2 has to end.</summary>
    PowerOff,

    /// <summary>PID 1 ends Stage 2, and the boot goes on.</summary>
    Stop,
}

/// <summary>A message between PID 1 and Stage 2: a short text, such as <c>ready os-0123abcd</c>.</summary>
/// <param name="Kind">What it says.</param>
/// <param name="Generation">The generation, always for <see cref="SystemMessageKind.Ready"/>, and possible for <see cref="SystemMessageKind.Restart"/>. Otherwise it is <see langword="null"/>.</param>
public readonly record struct SystemMessage(SystemMessageKind Kind, string? Generation = null)
{
    // In the order of the enumeration.
    private static readonly string[] s_names = ["alive", "ready", "restart", "reboot", "poweroff", "stop"];

    /// <summary>Gets the text that is sent.</summary>
    public override string ToString() => Generation is null ? s_names[(int)Kind] : $"{s_names[(int)Kind]} {Generation}";

    /// <summary>Reads the text of a message.</summary>
    /// <param name="text">The text.</param>
    /// <param name="message">The message.</param>
    /// <returns><see langword="false"/> if it is not exactly what <see cref="ToString"/> gives.</returns>
    public static bool TryParse(string text, out SystemMessage message)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] parts = text.Split(' ');
        int kind = Array.IndexOf(s_names, parts[0]);
        message = new SystemMessage((SystemMessageKind)kind, parts.Length == 2 ? parts[1] : null);
        return kind >= 0 && parts.Length switch
        {
            1 => message.Kind != SystemMessageKind.Ready,
            2 => message.Kind is SystemMessageKind.Ready or SystemMessageKind.Restart && GenerationStore.IsValidGenerationId(parts[1]),
            _ => false,
        };
    }
}

/// <summary>One end of the socket between PID 1 and Stage 2. No side ever waits for the other.</summary>
internal sealed class SystemLink(OwnedFd socket) : IDisposable
{
    /// <summary>The descriptor of Stage 2.</summary>
    internal const int ChildFd = 3;

    /// <summary>The environment variable with the number of the descriptor.</summary>
    internal const string EnvironmentVariable = "MELODY_LINK_FD";

    private const int MaxMessageSize = 256;

    /// <summary>One side can write nonsense, but not keep the other one busy with it.</summary>
    private const int MaxInvalid = 16;

    private static readonly Logger Log = LogManager.GetLogger("link");

    /// <summary>Gets the socket, to wait for messages.</summary>
    internal OwnedFd Socket => socket;

    /// <summary>Creates both ends.</summary>
    /// <returns>The end of PID 1, and the socket for Stage 2.</returns>
    /// <exception cref="LinuxException">The kernel has no socket.</exception>
    internal static (SystemLink Own, OwnedFd Other) Create()
    {
        (OwnedFd own, OwnedFd other) = UnixSocket.SocketPair().ThrowIfError("socketpair(link)");
        return (new SystemLink(own), other);
    }

    /// <summary>Takes the end of Stage 2 that PID 1 has given to this process. No process that this one starts gets it.</summary>
    /// <returns>The end, or <see langword="null"/> when PID 1 has not started this process.</returns>
    /// <exception cref="LinuxException">The descriptor of the environment does not exist.</exception>
    internal static SystemLink? TryOpenInherited()
    {
        if (Environment.GetEnvironmentVariable(EnvironmentVariable) != ChildFd.ToString(CultureInfo.InvariantCulture)) return null;
        LinuxIO.CloseRange(ChildFd, ChildFd, CloseRangeFlags.CloExec).ThrowIfError("close_range(link)");
        return new SystemLink(new OwnedFd(ChildFd));
    }

    /// <summary>Sends a message.</summary>
    /// <param name="message">The message.</param>
    /// <returns><see langword="false"/> if the other side is gone, or does not read.</returns>
    internal bool TrySend(SystemMessage message)
    {
        using FdPin pin = socket.Pin();
        return UnixSocket.SendMsg(pin.Fd, Encoding.ASCII.GetBytes(message.ToString()), flags: MsgFlags.DontWait).IsSuccess;
    }

    /// <summary>Gets the next message that has arrived.</summary>
    /// <param name="message">The message.</param>
    /// <returns><see langword="false"/> if none waits.</returns>
    internal bool TryReceive(out SystemMessage message)
    {
        message = default;
        using FdPin pin = socket.Pin();
        Span<byte> buffer = stackalloc byte[MaxMessageSize];
        for (int i = 0; i < MaxInvalid; i++)
        {
            LinuxResult<UnixRecvResult> result = UnixSocket.RecvMsg(pin.Fd, buffer, maxFds: 0, MsgFlags.DontWait);
            if (result.TryGetValue(out UnixRecvResult? received))
            {
                if (received.BytesReceived == 0) return false;
                if (SystemMessage.TryParse(Encoding.ASCII.GetString(buffer[..received.BytesReceived]), out message)) return true;
            }
            else if (result.Error == LinuxError.Interrupted)
            {
                continue;
            }
            else if (result.Error != LinuxError.MessageTooLong && result.Error != LinuxError.BadMessage)
            {
                return false;
            }
            Log.Warn("A message between PID 1 and Stage 2 is not valid.");
        }
        return false;
    }

    /// <inheritdoc />
    public void Dispose() => socket.Dispose();
}
