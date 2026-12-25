// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;

namespace XenoAtom.Melody.Remote;

/// <summary>The connection behind all clients of one contract. It opens with the first call, and again with the first call after its end.</summary>
internal sealed class RemoteContract(DeviceLink link, string contract, int version, JsonRpcOptions options) : IJsonRpcConnectionProvider
{
    private readonly Lock _gate = new();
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

    /// <summary>Gives up a connection whose other side is gone. The next call opens another one.</summary>
    /// <param name="before">Only a connection that has begun before this timestamp.</param>
    internal void Renew(long before = long.MaxValue)
    {
        JsonRpcConnection? connection;
        lock (_gate)
        {
            if (_begun >= before) return;
            (connection, _connection) = (_connection, null);
        }
        // The open calls can ask for the next connection at once. Nobody answers on this one, so nobody waits for its end.
        _ = connection?.CloseAsync().AsTask();
    }

    internal async ValueTask CloseAsync()
    {
        JsonRpcConnection? connection;
        lock (_gate)
        {
            _isClosed = true;
            connection = _connection;
        }
        if (connection is not null) await connection.CloseAsync().ConfigureAwait(false);
    }
}
