// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.WebSockets;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

// Connections into the process of a service.
public sealed partial class MelodyDevice
{
    private const int MaxTunnelAnswer = 64 * 1024;

    private static readonly TimeSpan s_tunnelCloseTimeout = TimeSpan.FromSeconds(2);

    /// <summary>Connects with the process of a service that runs for development. With <see cref="TunnelKind.HotReload"/>, it waits until the service connects, which can take any time.</summary>
    /// <param name="request">What to connect with.</param>
    /// <param name="cancellationToken">Stops to wait. An open connection stays.</param>
    /// <returns>The connection. Each side can read and write at the same time. It ends when the service closes it, and with the process of the service. The caller disposes it.</returns>
    /// <exception cref="JsonRpcException">The machine refuses it, with the codes of <see cref="IDeploy.OpenTunnelAsync"/>, or the machine does not answer.</exception>
    public async Task<Stream> OpenTunnelAsync(TunnelRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        WebSocket webSocket = await _link.OpenWebSocketAsync("tunnel", "a tunnel", cancellationToken).ConfigureAwait(false);
        try
        {
            await webSocket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(request, TunnelJson.Default.TunnelRequest), WebSocketMessageType.Text, endOfMessage: true, cancellationToken).ConfigureAwait(false);
            TunnelAnswer answer = await ReadTunnelAnswerAsync(webSocket, cancellationToken).ConfigureAwait(false);
            if (answer.Error is { } error) throw new JsonRpcException(error.Code, error.Message);
            return WebSocketStream.Create(webSocket, WebSocketMessageType.Binary, s_tunnelCloseTimeout);
        }
        catch (Exception exception)
        {
            webSocket.Dispose();
            if (exception is WebSocketException && !cancellationToken.IsCancellationRequested) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"The connection to {Name} has ended before the tunnel was open: {DeviceLink.Describe(exception)}.", exception);
            throw;
        }
    }

    private async Task<TunnelAnswer> ReadTunnelAnswerAsync(WebSocket webSocket, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[MaxTunnelAnswer];
        for (int length = 0; length < buffer.Length;)
        {
            ValueWebSocketReceiveResult received = await webSocket.ReceiveAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (received.MessageType == WebSocketMessageType.Close) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"{Name} has closed the tunnel before it was open{(string.IsNullOrEmpty(webSocket.CloseStatusDescription) ? "." : $": {webSocket.CloseStatusDescription}.")}");
            length += received.Count;
            if (received.EndOfMessage) return JsonSerializer.Deserialize(buffer.AsSpan(0, length), TunnelJson.Default.TunnelAnswer)!;
        }
        throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"The first message of {Name} in a tunnel is too large.");
    }
}
