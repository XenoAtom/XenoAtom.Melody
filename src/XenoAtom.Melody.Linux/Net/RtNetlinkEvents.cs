using System.Buffers;

namespace XenoAtom.Melody.Linux.Net;

/// <summary>
/// What a <see cref="RtNetlinkEvents"/> hears about (<c>RTMGRP_*</c>).
/// </summary>
[Flags]
public enum RtNetlinkGroups : uint
{
    /// <summary>Nothing.</summary>
    None = 0,
    /// <summary>Cards that come, go, or change, their cable included (<c>RTMGRP_LINK</c>).</summary>
    Links = 0x001,
    /// <summary>IPv4 addresses (<c>RTMGRP_IPV4_IFADDR</c>).</summary>
    IPv4Addresses = 0x010,
    /// <summary>IPv4 routes (<c>RTMGRP_IPV4_ROUTE</c>).</summary>
    IPv4Routes = 0x040,
    /// <summary>IPv6 addresses (<c>RTMGRP_IPV6_IFADDR</c>).</summary>
    IPv6Addresses = 0x100,
    /// <summary>IPv6 routes (<c>RTMGRP_IPV6_ROUTE</c>).</summary>
    IPv6Routes = 0x400,
}

/// <summary>
/// Tells that something in the network of this machine has changed. An event does not say what: the kernel drops events when many come
/// at once, so the only safe answer to one is to read the lists of <see cref="RtNetlinkConnection"/> again.
/// </summary>
public sealed class RtNetlinkEvents : IDisposable
{
    private const int MaxDatagrams = 4096;

    private RtNetlinkEvents(OwnedFd socket) => Socket = socket;

    /// <summary>
    /// Gets the socket. It can be read when something has changed since the last <see cref="Clear"/>.
    /// </summary>
    public OwnedFd Socket { get; }

    /// <summary>Opens a socket that hears about changes.</summary>
    /// <param name="groups">What it hears about.</param>
    /// <returns>The events, or the error of the kernel.</returns>
    public static LinuxResult<RtNetlinkEvents> Open(RtNetlinkGroups groups)
    {
        var socket = NetlinkSocket.Create(NetlinkProtocol.Route, (uint)groups);
        return socket.IsError ? socket.Error : LinuxResult<RtNetlinkEvents>.Success(new RtNetlinkEvents(socket.Value));
    }

    /// <summary>
    /// Forgets all events until now. Call it before reading the lists, so that no change is missed.
    /// </summary>
    /// <returns><see langword="false"/> when events come faster than they are read. The socket can still be read then.</returns>
    /// <exception cref="ObjectDisposedException">The events are closed.</exception>
    public bool Clear()
    {
        using var lease = Socket.Borrow();
        var buffer = ArrayPool<byte>.Shared.Rent(256);
        try
        {
            return Drain(lease.Fd, buffer, MaxDatagrams);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    public void Dispose() => Socket.Dispose();

    // A datagram that is longer than the buffer is an error too, and is gone. Only "try again" says that the queue is empty.
    internal static bool Drain(BorrowedFd socket, Span<byte> buffer, int maxDatagrams)
    {
        for (var i = 0; i < maxDatagrams; i++)
        {
            if (NetlinkSocket.Receive(socket, buffer, out _).Error == LinuxError.TryAgain) return true;
        }

        return false;
    }
}
