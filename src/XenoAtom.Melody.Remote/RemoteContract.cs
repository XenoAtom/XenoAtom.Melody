// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Remote;

/// <summary>The connection behind all clients of one contract. It opens with the first call, and again with the first call after its end.</summary>
internal sealed class RemoteContract(DeviceLink link, string contract, int version, JsonRpcOptions options) : IJsonRpcConnectionProvider
{
    private readonly Lock _gate = new();
    private readonly List<JsonRpcConnection> _older = [];
    private JsonRpcConnection? _connection;
    private long _begun;
    private bool _isClosed;

    public JsonRpcConnection GetConnection()
    {
        lock (_gate)
        {
            if (_isClosed) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"{contract} cannot be called anymore, because this side has closed the connection to the machine.");
            if (_connection is { Closed.IsCancellationRequested: false }) return _connection;
            _connection = new JsonRpcConnection(cancellationToken => link.OpenAsync(contract, version, cancellationToken), options);
            _begun = TimeProvider.System.GetTimestamp();
            _ = _connection.Completion.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default); // Each call tells it.
            _connection.Start();
            return _connection;
        }
    }

    /// <summary>Gets when the last connection has begun, as a timestamp of <see cref="TimeProvider.System"/>.</summary>
    internal long Begun
    {
        get
        {
            lock (_gate) return _begun;
        }
    }

    /// <summary>
    /// Opens another connection for the next call, because a machine that has lost its power has forgotten this one without a word. When it still works, its open calls go on.
    /// </summary>
    /// <param name="before">Only when the connection has begun before this timestamp.</param>
    internal void Replace(long before)
    {
        lock (_gate)
        {
            if (_connection is null || _begun >= before) return;
            _older.RemoveAll(static connection => connection.Closed.IsCancellationRequested);
            _older.Add(_connection);
            _connection = null;
        }
    }

    /// <summary>Gives up the connections, whose other side is gone. The next call opens another one.</summary>
    internal void Renew()
    {
        // The open calls can ask for the next connection at once. Nobody answers on these, so nobody waits for their end.
        foreach (JsonRpcConnection connection in Take(isLast: false)) _ = connection.CloseAsync().AsTask();
    }

    internal async ValueTask CloseAsync() => await Task.WhenAll(Take(isLast: true).Select(static connection => connection.CloseAsync().AsTask())).ConfigureAwait(false);

    private JsonRpcConnection[] Take(bool isLast)
    {
        lock (_gate)
        {
            _isClosed |= isLast;
            JsonRpcConnection[] all = _connection is null ? [.. _older] : [.. _older, _connection];
            _older.Clear();
            _connection = null;
            return all;
        }
    }
}
