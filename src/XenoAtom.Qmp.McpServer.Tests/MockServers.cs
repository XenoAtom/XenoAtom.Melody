// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace XenoAtom.Qmp.McpServer.Tests;

internal sealed class MockTcpQmpServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<string, JsonElement?, (bool Ok, string JsonOrErrorClass, string? ErrorDesc)> _handler;
    private readonly Task _acceptTask;
    private readonly ConcurrentBag<Task> _clients = [];

    public MockTcpQmpServer(Func<string, JsonElement?, (bool Ok, string JsonOrErrorClass, string? ErrorDesc)> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public IPEndPoint EndPoint { get; }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _clients.Add(HandleClientAsync(client));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (NetworkStream stream = client.GetStream())
        {
            try
            {
                await WriteLineAsync(stream, """{"QMP": {"version": {"qemu": {"micro": 0, "minor": 0, "major": 11}, "package": "mcp-mock"}, "capabilities": []}}""", _cts.Token).ConfigureAwait(false);

                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                while (!_cts.IsCancellationRequested)
                {
                    string? line = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    using JsonDocument doc = JsonDocument.Parse(line);
                    JsonElement root = doc.RootElement;
                    string cmd = root.GetProperty("execute").GetString()!;
                    string id = root.GetProperty("id").GetString()!;
                    JsonElement? args = root.TryGetProperty("arguments", out JsonElement a) ? a.Clone() : null;

                    if (cmd == "qmp_capabilities")
                    {
                        await WriteLineAsync(stream, $"{{\"id\": {JsonSerializer.Serialize(id)}, \"return\": {{}}}}", _cts.Token).ConfigureAwait(false);
                        continue;
                    }

                    var (ok, payloadOrClass, errDesc) = _handler(cmd, args);
                    if (ok)
                    {
                        await WriteLineAsync(stream, $"{{\"id\": {JsonSerializer.Serialize(id)}, \"return\": {payloadOrClass}}}", _cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteLineAsync(
                            stream,
                            $"{{\"id\": {JsonSerializer.Serialize(id)}, \"error\": {{\"class\": {JsonSerializer.Serialize(payloadOrClass)}, \"desc\": {JsonSerializer.Serialize(errDesc ?? string.Empty)}}}}}",
                            _cts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private static async Task WriteLineAsync(Stream stream, string line, CancellationToken ct)
    {
        byte[] data = Encoding.UTF8.GetBytes(line + "\r\n");
        await stream.WriteAsync(data, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptTask.ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await Task.WhenAll(_clients).ConfigureAwait(false);
        }
        finally
        {
            _cts.Dispose();
        }
    }
}

internal sealed class MockGuestChannelServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<string, JsonElement?, (bool Ok, string PayloadJson, string? Error)> _handler;
    private readonly Task _acceptTask;
    private readonly ConcurrentBag<Task> _clients = [];

    public MockGuestChannelServer(Func<string, JsonElement?, (bool Ok, string PayloadJson, string? Error)> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public IPEndPoint EndPoint { get; }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                _clients.Add(HandleClientAsync(client));
            }
        }
        catch
        {
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (NetworkStream stream = client.GetStream())
        {
            try
            {
                byte[] lenBuf = new byte[4];
                while (!_cts.IsCancellationRequested)
                {
                    if (!await ReadExactAsync(stream, lenBuf, _cts.Token).ConfigureAwait(false))
                    {
                        break;
                    }

                    uint length = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
                    if (length is 0 or > MelodyGuestChannelClient.DefaultMaxFrameBytes)
                        throw new InvalidDataException("Invalid test-server guest frame length.");
                    byte[] body = new byte[length];
                    if (!await ReadExactAsync(stream, body, _cts.Token).ConfigureAwait(false))
                    {
                        break;
                    }

                    using JsonDocument doc = JsonDocument.Parse(body);
                    JsonElement root = doc.RootElement;
                    string id = root.GetProperty("id").GetString()!;
                    string op = root.GetProperty("op").GetString()!;
                    JsonElement? payload = root.TryGetProperty("payload", out JsonElement p) ? p.Clone() : null;

                    var (ok, responsePayloadJson, error) = _handler(op, payload);
                    string envelopeJson = ok
                        ? $"{{\"version\":1,\"id\":{JsonSerializer.Serialize(id)},\"ok\":true,\"payload\":{responsePayloadJson}}}"
                        : $"{{\"version\":1,\"id\":{JsonSerializer.Serialize(id)},\"ok\":false,\"error\":{JsonSerializer.Serialize(error ?? "error")}}}";

                    byte[] respBytes = Encoding.UTF8.GetBytes(envelopeJson);
                    byte[] respLen = new byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(respLen, (uint)respBytes.Length);
                    await stream.WriteAsync(respLen, _cts.Token).ConfigureAwait(false);
                    await stream.WriteAsync(respBytes, _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(offset), ct).ConfigureAwait(false);
            if (n == 0)
            {
                return false;
            }

            offset += n;
        }

        return true;
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptTask.ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await Task.WhenAll(_clients).ConfigureAwait(false);
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
