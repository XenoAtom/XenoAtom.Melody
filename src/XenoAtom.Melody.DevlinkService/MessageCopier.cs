// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.WebSockets;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// Copies the messages of a contract between a service and the PC: one message is one text message of the WebSocket. It does not read them, and the service checks them as those of everybody.
/// </summary>
/// <remarks>
/// It copies one message at a time in each direction, and takes the next one only when the other side has taken this one. So a slow PC holds nobody back: the service sees a client that does not
/// read, and ends the connection by itself.
/// </remarks>
internal static class MessageCopier
{
    /// <summary>The largest message, as on each connection of the machine.</summary>
    internal const int MaxMessageBytes = 64 * 1024;

    /// <summary>After the end of one side, the other one has this time to take the rest and to end too. The stop of the service has less, because it does not wait longer itself.</summary>
    private static readonly TimeSpan s_closeTimeout = TimeSpan.FromSeconds(2), s_stopTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Copies until one of both sides ends.</summary>
    /// <param name="pc">The WebSocket of the PC. The caller disposes it.</param>
    /// <param name="service">The connection to the service. The caller disposes it.</param>
    /// <param name="gone">Tells that the PC has disappeared. Nobody else notices it while the service does not take the last message of the PC.</param>
    /// <param name="stopping">Ends the copy, and tells it to the PC.</param>
    internal static async Task RunAsync(WebSocket pc, IJsonRpcTransport service, CancellationToken gone, CancellationToken stopping)
    {
        // Ends what still waits for one of both sides, so neither a PC nor a service that does not read can hold back the end.
        using var timeout = new CancellationTokenSource();
        using var isEnding = CancellationTokenSource.CreateLinkedTokenSource(gone, stopping);
        Task<string?> toPc = CopyToPcAsync(service, pc, timeout.Token);
        Task<bool> toService = CopyToServiceAsync(pc, service, timeout.Token);
        try
        {
            bool hasServiceEnded = await Task.WhenAny(toPc, toService, Task.Delay(Timeout.Infinite, isEnding.Token)).ConfigureAwait(false) == toPc;
            timeout.CancelAfter(stopping.IsCancellationRequested ? s_stopTimeout : s_closeTimeout);
            bool isTooLarge = false;
            if (!hasServiceEnded)
            {
                // The PC has closed or has disappeared, and what it has sent before still reaches the service. Or melody.devlink stops.
                if (!stopping.IsCancellationRequested) isTooLarge = await toService.ConfigureAwait(false);
                await service.DisposeAsync().ConfigureAwait(false);
            }

            // The PC has the last message of the service, which can be its reason. With a proper end of the WebSocket it also reads it.
            string? failure = await toPc.ConfigureAwait(false);
            (WebSocketCloseStatus status, string? description) = stopping.IsCancellationRequested ? (WebSocketCloseStatus.EndpointUnavailable, "melody.devlink stops")
                : isTooLarge ? (WebSocketCloseStatus.MessageTooBig, $"A message has at most {MaxMessageBytes} bytes.")
                : hasServiceEnded && failure is not null ? (WebSocketCloseStatus.InternalServerError, failure)
                : (WebSocketCloseStatus.NormalClosure, null);
            if (pc.State is WebSocketState.Open or WebSocketState.CloseReceived) await pc.CloseOutputAsync(status, description, timeout.Token).ConfigureAwait(false);
            await toService.ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The PC does not answer anymore.
        }
        finally
        {
            // It changes nothing after a proper end.
            await timeout.CancelAsync().ConfigureAwait(false);
            await service.DisposeAsync().ConfigureAwait(false);
            pc.Abort();
            await Task.WhenAll(toPc, toService).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Copies what the service sends.</summary>
    /// <returns>Why the connection is broken, or <see langword="null"/> when the service has closed it.</returns>
    private static async Task<string?> CopyToPcAsync(IJsonRpcTransport service, WebSocket pc, CancellationToken cancellationToken)
    {
        while (true)
        {
            JsonRpcMessage? message;
            try
            {
                // It arrives on the loop of this service, which has more to do than to encrypt it.
                message = await service.ReceiveAsync(MaxMessageBytes, CancellationToken.None).AsTask().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }
            catch (Exception exception)
            {
                return exception is JsonRpcException { Code: JsonRpcErrorCodes.Exhausted } ? "The service has sent a message that is too large." : "The connection to the service is broken.";
            }
            if (message is null) return null;

            // A descriptor cannot leave the machine. The rest of the message can, so only the call that has asked for it fails, on the PC.
            foreach (IDisposable attachment in message.Value.Attachments) attachment.Dispose();
            await pc.SendAsync(message.Value.Json, WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Copies what the PC sends, until it closes the WebSocket.</summary>
    /// <returns><see langword="true"/> if it ends because a message is too large.</returns>
    private static async Task<bool> CopyToServiceAsync(WebSocket pc, IJsonRpcTransport service, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[MaxMessageBytes];
        int length = 0;
        bool isOpen = true;
        while (true)
        {
            ValueWebSocketReceiveResult received = await pc.ReceiveAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (received.MessageType == WebSocketMessageType.Close) return false;
            length += received.Count;
            if (!received.EndOfMessage)
            {
                if (length == buffer.Length) return true;
                continue;
            }

            // An empty packet is the end of a connection for the service.
            if (length > 0 && isOpen)
            {
                try
                {
                    await service.SendAsync(new JsonRpcMessage(buffer.AsMemory(0, length)), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The service has closed, and its reason is on its way to the PC. Until then the PC can still send.
                    isOpen = false;
                }
            }
            length = 0;
        }
    }
}
