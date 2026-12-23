// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// Connects the PC with the process of a service. The first message of the PC is a <see cref="TunnelRequest"/>, and the answer a <see cref="TunnelAnswer"/>. After that, it copies the bytes in both
/// directions without reading them. System decides what can be reached: this service only gets the connection.
/// </summary>
/// <param name="open">Asks System for the connection. It throws a <see cref="JsonRpcException"/> when there is none.</param>
/// <remarks>Each direction has one buffer, and the next bytes are taken only when the other side has taken these. So a slow side holds back only its own tunnel.</remarks>
internal sealed class TunnelServer(Func<TunnelRequest, CancellationToken, Task<Socket>> open)
{
    /// <summary>The most that is sent at once, and the longest request.</summary>
    internal const int BufferLength = 64 * 1024;

    /// <summary>After the end of the service, a PC with a slow network has this time to take the rest.</summary>
    private static readonly TimeSpan s_restTimeout = TimeSpan.FromSeconds(30);

    /// <summary>After the end of the PC, the service has this time to take the rest. When the PC has disappeared or this service stops, there is less.</summary>
    private static readonly TimeSpan s_closeTimeout = TimeSpan.FromSeconds(2), s_stopTimeout = TimeSpan.FromSeconds(1);

    /// <summary>How many tunnels can be open. A profiler needs up to three.</summary>
    internal const int MaxOpen = 32;

    private int _openCount;

    /// <summary>Gets how many tunnels are open or wait for the service.</summary>
    internal int OpenCount => Volatile.Read(ref _openCount);

    /// <summary>Gets how long the PC can take for its request.</summary>
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Serves a tunnel until one of both sides ends.</summary>
    /// <param name="pc">The WebSocket of the PC. The caller disposes it.</param>
    /// <param name="gone">Tells that the PC has disappeared.</param>
    /// <param name="stopping">Ends the tunnel, and tells it to the PC.</param>
    internal async Task RunAsync(WebSocket pc, CancellationToken gone, CancellationToken stopping)
    {
        using var isEnding = CancellationTokenSource.CreateLinkedTokenSource(gone, stopping);
        Task end = Task.Delay(Timeout.Infinite, isEnding.Token);

        // Ends what still waits for one of both sides, so neither a PC nor a service that does not read can hold back the end.
        using var stopTimeout = new CancellationTokenSource();
        using CancellationTokenRegistration startsStop = isEnding.Token.Register(() => stopTimeout.CancelAfter(s_stopTimeout));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopTimeout.Token);
        bool isOverLimit = Interlocked.Increment(ref _openCount) > MaxOpen;
        Task lastRead = Task.CompletedTask;
        try
        {
            byte[] buffer = new byte[BufferLength];
            Task<TunnelRequest?> reading = ReadRequestAsync(pc, buffer, timeout.Token);
            lastRead = reading;
            if (await Task.WhenAny(reading, end, Task.Delay(RequestTimeout, isEnding.Token)).ConfigureAwait(false) != reading) return;
            TunnelRequest? request = await reading.ConfigureAwait(false);

            // System can wait for the service for a long time. Meanwhile, only this tells that the PC has closed the tunnel: it sends nothing before the answer.
            Task<ValueWebSocketReceiveResult> next = pc.ReceiveAsync(buffer.AsMemory(), timeout.Token).AsTask();
            lastRead = next;
            if (request is null || isOverLimit)
            {
                await RefuseAsync(pc, next, request is null
                    ? new TunnelError(JsonRpcErrorCodes.InvalidParams, "The first message has to be a TunnelRequest that this version of Melody knows.")
                    : new TunnelError(JsonRpcErrorCodes.Exhausted, $"The PCs of this machine have {MaxOpen} open tunnels to it, and more are not possible. Close some of the profilers that use it."), timeout).ConfigureAwait(false);
                return;
            }
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(isEnding.Token);
            Task<Socket> service = open(request, opening.Token);
            await Task.WhenAny(service, next, end).ConfigureAwait(false);
            if (!service.IsCompleted)
            {
                await opening.CancelAsync().ConfigureAwait(false);
                _ = DisposeLateAsync(service);
                timeout.CancelAfter(s_closeTimeout);
                await CloseAsync(pc, stopping, timeout.Token).ConfigureAwait(false);
                await next.ConfigureAwait(false);
                return;
            }

            Socket socket;
            try
            {
                socket = await service.ConfigureAwait(false);
            }
            catch (JsonRpcException exception)
            {
                await RefuseAsync(pc, next, new TunnelError(exception.Code, exception.Message), timeout).ConfigureAwait(false);
                return;
            }
            using (socket)
            {
                await SendAnswerAsync(pc, new TunnelAnswer(), timeout.Token).ConfigureAwait(false);
                await CopyAsync(pc, socket, next, buffer, end, stopping, timeout).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The PC does not answer anymore.
        }
        finally
        {
            // It changes nothing after a proper end.
            await timeout.CancelAsync().ConfigureAwait(false);
            pc.Abort();

            // The caller disposes the WebSocket, which nobody may read then.
            await lastRead.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            Interlocked.Decrement(ref _openCount);
        }
    }

    private static async Task CopyAsync(WebSocket pc, Socket service, Task<ValueWebSocketReceiveResult> next, byte[] buffer, Task end, CancellationToken stopping, CancellationTokenSource timeout)
    {
        // A small answer must not wait for the next one. A Unix socket has no such option, and needs none.
        if (service.ProtocolType == ProtocolType.Tcp) service.NoDelay = true;
        Task toPc = CopyToPcAsync(service, pc, timeout.Token);
        Task toService = CopyToServiceAsync(pc, service, next, buffer, timeout.Token);
        try
        {
            if (await Task.WhenAny(toPc, toService, end).ConfigureAwait(false) == toPc)
            {
                service.Dispose();
                timeout.CancelAfter(s_restTimeout);
            }
            else if (!end.IsCompleted)
            {
                // The service gets what the PC has sent before, and can still answer it.
                timeout.CancelAfter(s_closeTimeout);
                Shutdown(service);
                await toPc.ConfigureAwait(false);
            }

            // With a proper end of the WebSocket, the PC also reads the last bytes before it.
            await CloseAsync(pc, stopping, timeout.Token).ConfigureAwait(false);
            await toService.ConfigureAwait(false);
        }
        finally
        {
            await timeout.CancelAsync().ConfigureAwait(false);
            service.Dispose();
            pc.Abort();
            await Task.WhenAll(toPc, toService).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Copies until the service closes its side.</summary>
    private static async Task CopyToPcAsync(Socket service, WebSocket pc, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[BufferLength];
        while (true)
        {
            int length;
            try
            {
                length = await service.ReceiveAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch (SocketException)
            {
                // The process has ended while it still had something to read.
                return;
            }
            if (length == 0) return;
            await pc.SendAsync(buffer.AsMemory(0, length), WebSocketMessageType.Binary, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Copies until the PC closes the WebSocket.</summary>
    private static async Task CopyToServiceAsync(WebSocket pc, Socket service, Task<ValueWebSocketReceiveResult> next, byte[] buffer, CancellationToken cancellationToken)
    {
        bool isOpen = true;
        while (true)
        {
            ValueWebSocketReceiveResult received = await next.ConfigureAwait(false);
            if (received.MessageType != WebSocketMessageType.Binary) return;
            for (int sent = 0; isOpen && sent < received.Count;)
            {
                try
                {
                    sent += await service.SendAsync(buffer.AsMemory(sent, received.Count - sent), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
                {
                    // The service has closed, and its last bytes are on their way to the PC. Until then the PC can still send.
                    isOpen = false;
                }
            }
            next = pc.ReceiveAsync(buffer.AsMemory(), cancellationToken).AsTask();
        }
    }

    private static async Task<TunnelRequest?> ReadRequestAsync(WebSocket pc, byte[] buffer, CancellationToken cancellationToken)
    {
        for (int length = 0; length < buffer.Length;)
        {
            ValueWebSocketReceiveResult received = await pc.ReceiveAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (received.MessageType != WebSocketMessageType.Text) return null;
            length += received.Count;
            if (!received.EndOfMessage) continue;
            try
            {
                return JsonSerializer.Deserialize(buffer.AsSpan(0, length), TunnelJson.Default.TunnelRequest) is { } request && Enum.IsDefined(request.Kind) ? request : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>Closes the tunnel with an error. The reason of a WebSocket has at most 123 bytes, which is too short for a text that helps, so it is a message.</summary>
    /// <param name="pc">The WebSocket.</param>
    /// <param name="next">What the PC sends next. It ends when the PC has read the error.</param>
    /// <param name="error">The error.</param>
    /// <param name="timeout">Limits the time for it.</param>
    private static async Task RefuseAsync(WebSocket pc, Task<ValueWebSocketReceiveResult> next, TunnelError error, CancellationTokenSource timeout)
    {
        timeout.CancelAfter(s_closeTimeout);
        await SendAnswerAsync(pc, new TunnelAnswer(error), timeout.Token).ConfigureAwait(false);
        await pc.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false);
        await next.ConfigureAwait(false);
    }

    private static Task SendAnswerAsync(WebSocket pc, TunnelAnswer answer, CancellationToken cancellationToken) =>
        pc.SendAsync(JsonSerializer.SerializeToUtf8Bytes(answer, TunnelJson.Default.TunnelAnswer), WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

    private static Task CloseAsync(WebSocket pc, CancellationToken stopping, CancellationToken cancellationToken) => pc.State switch
    {
        not (WebSocketState.Open or WebSocketState.CloseReceived) => Task.CompletedTask,
        _ when stopping.IsCancellationRequested => pc.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "melody.devlink stops", cancellationToken),
        _ => pc.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken),
    };

    /// <summary>Closes a connection that came after its tunnel had ended.</summary>
    private static async Task DisposeLateAsync(Task<Socket> service)
    {
        try
        {
            (await service.ConfigureAwait(false)).Dispose();
        }
        catch (Exception exception) when (exception is JsonRpcException or OperationCanceledException)
        {
        }
    }

    private static void Shutdown(Socket service)
    {
        try
        {
            service.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException)
        {
            // The other side has closed already.
        }
    }
}
