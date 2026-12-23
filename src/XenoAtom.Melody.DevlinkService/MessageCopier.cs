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

    /// <summary>How long the second direction can go on after the end of the first one.</summary>
    private static readonly TimeSpan s_closeTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Copies until one of both sides ends.</summary>
    /// <param name="pc">The WebSocket of the PC. The caller disposes it.</param>
    /// <param name="service">The connection to the service. The caller disposes it.</param>
    /// <param name="stopping">Ends the copy, and tells it to the PC.</param>
    internal static async Task RunAsync(WebSocket pc, IJsonRpcTransport service, CancellationToken stopping)
    {
        using CancellationTokenRegistration stop = stopping.UnsafeRegister(static state => _ = ((IJsonRpcTransport)state!).DisposeAsync(), service);
        Task<string?> toPc = CopyToPcAsync(service, pc);
        Task toService = CopyToServiceAsync(pc, service);
        try
        {
            if (await Task.WhenAny(toPc, toService).ConfigureAwait(false) == toService)
            {
                // The PC has closed, or has disappeared. What it has sent before still reaches the service.
                await service.DisposeAsync().ConfigureAwait(false);
                await toPc.WaitAsync(s_closeTimeout, CancellationToken.None).ConfigureAwait(false);
                await CloseAsync(WebSocketCloseStatus.NormalClosure, null).ConfigureAwait(false);
            }
            else
            {
                // The PC has the last message of the service, which can be its reason. With a proper end of the WebSocket it also reads it.
                string? failure = await toPc.ConfigureAwait(false);
                await (stopping.IsCancellationRequested ? CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "melody.devlink stops")
                    : failure is null ? CloseAsync(WebSocketCloseStatus.NormalClosure, null)
                    : CloseAsync(WebSocketCloseStatus.InternalServerError, failure)).ConfigureAwait(false);
                await toService.WaitAsync(s_closeTimeout, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is TimeoutException or WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The PC does not answer anymore.
        }
        finally
        {
            // Ends what still waits. It changes nothing after a proper end.
            await service.DisposeAsync().ConfigureAwait(false);
            pc.Abort();
            await Task.WhenAll(toPc, toService).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task CloseAsync(WebSocketCloseStatus status, string? description)
        {
            if (pc.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
            using var timeout = new CancellationTokenSource(s_closeTimeout);
            await pc.CloseOutputAsync(status, description, timeout.Token).ConfigureAwait(false);
        }
    }

    /// <summary>Copies what the service sends.</summary>
    /// <returns>Why the connection is broken, or <see langword="null"/> when the service has closed it.</returns>
    private static async Task<string?> CopyToPcAsync(IJsonRpcTransport service, WebSocket pc)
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
            await pc.SendAsync(message.Value.Json, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>Copies what the PC sends, until it closes the WebSocket.</summary>
    private static async Task CopyToServiceAsync(WebSocket pc, IJsonRpcTransport service)
    {
        byte[] buffer = new byte[MaxMessageBytes];
        int length = 0;
        bool isOpen = true;
        while (true)
        {
            ValueWebSocketReceiveResult received = await pc.ReceiveAsync(buffer.AsMemory(length), CancellationToken.None).ConfigureAwait(false);
            if (received.MessageType == WebSocketMessageType.Close) return;
            length += received.Count;
            if (!received.EndOfMessage)
            {
                if (length < buffer.Length) continue;
                await pc.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, $"A message has at most {MaxMessageBytes} bytes.", CancellationToken.None).ConfigureAwait(false);
                return;
            }

            // An empty packet is the end of a connection for the service.
            if (length > 0 && isOpen)
            {
                try
                {
                    await service.SendAsync(new JsonRpcMessage(buffer.AsMemory(0, length)), CancellationToken.None).ConfigureAwait(false);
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
