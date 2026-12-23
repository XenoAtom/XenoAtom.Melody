// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>The connection of the agent in a service with <c>dotnet watch</c> on this PC. It has one, because <c>dotnet watch</c> accepts no second agent for a program that it has started.</summary>
internal sealed class HotReloadLink : IAsyncDisposable
{
    private static readonly TimeSpan s_delay = TimeSpan.FromMilliseconds(100);

    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private HotReloadLink(MelodyDevice device, string service, IPEndPoint watch) => Ended = RunAsync(device, new TunnelRequest(TunnelKind.HotReload, service), watch);

    /// <summary>Gets what ends when the agent of the service has connected. It never fails.</summary>
    public Task Connected => _connected.Task;

    /// <summary>Gets the end of the connection: why it broke, or <see langword="null"/> when the process of the service has closed it.</summary>
    public Task<string?> Ended { get; }

    /// <summary>Starts to wait for the agent. The service can start before the machine knows that somebody waits: its agent has 5 seconds.</summary>
    /// <param name="device">The machine.</param>
    /// <param name="service">The id of the service.</param>
    /// <param name="watch">Where <c>dotnet watch</c> waits for the agent.</param>
    public static HotReloadLink Start(MelodyDevice device, string service, IPEndPoint watch) => new(device, service, watch);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await Ended;
        _stop.Dispose();
    }

    private async Task<string?> RunAsync(MelodyDevice device, TunnelRequest request, IPEndPoint watch)
    {
        try
        {
            await using Stream service = await OpenAsync(device, request);
            using var socket = new Socket(watch.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(watch, _stop.Token);
            await using var watcher = new NetworkStream(socket);
            _connected.TrySetResult();
            Task toWatch = service.CopyToAsync(watcher, _stop.Token), toService = watcher.CopyToAsync(service, _stop.Token);
            Task first = await Task.WhenAny(toWatch, toService);

            // The other direction ends with it, and nobody asks for its error.
            await _stop.CancelAsync();
            await Task.WhenAll(toWatch, toService).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await first;
            return first == toWatch ? null : "'dotnet watch' has closed it";
        }
        catch (Exception exception) when (exception is IOException or SocketException or WebSocketException or JsonRpcException or OperationCanceledException)
        {
            return exception.Message;
        }
    }

    private async Task<Stream> OpenAsync(MelodyDevice device, TunnelRequest request)
    {
        while (true)
        {
            try
            {
                return await device.OpenTunnelAsync(request, _stop.Token);
            }
            catch (JsonRpcException exception) when (exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded)
            {
                // The deployment can stop what is between the PC and System for a moment.
                await Task.Delay(s_delay, _stop.Token);
            }
        }
    }
}
