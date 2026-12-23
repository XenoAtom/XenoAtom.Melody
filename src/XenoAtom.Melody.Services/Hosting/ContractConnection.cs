// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services;

/// <summary>
/// The connection behind all clients of one contract. It opens with the first call, and again with the first call after its end.
/// </summary>
/// <param name="contract">The contract.</param>
/// <param name="open">Gives the other end to the one who knows the service. It does not own the descriptor.</param>
/// <param name="options">The settings of the connections.</param>
/// <param name="platform">Creates the two ends.</param>
/// <param name="loop">The loop that reads.</param>
/// <param name="getFailure">Tells why there is no service anymore, or <see langword="null"/>.</param>
internal sealed class ContractConnection(JsonRpcContractInfo contract, Func<JsonRpcContractInfo, OwnedFd, Task> open, JsonRpcOptions options, ServicePlatform platform, ServiceLoop loop,
    Func<JsonRpcException?>? getFailure = null)
    : IJsonRpcConnectionProvider
{
    private readonly Lock _gate = new();
    private JsonRpcConnection? _connection;
    private bool _isClosed;

    public JsonRpcConnection GetConnection()
    {
        JsonRpcConnection connection;
        OwnedFd other;
        lock (_gate)
        {
            if (_isClosed) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"{contract.Name} cannot be called anymore, because this side has stopped.");
            if (_connection is { Closed.IsCancellationRequested: false }) return _connection;
            if (getFailure?.Invoke() is { } failure) throw failure;
            (IJsonRpcTransport own, other) = platform.CreatePair(loop, ServicePlatform.GetMaxAttachments(contract));
            _connection = connection = new JsonRpcConnection(own, options);
        }

        // Another thread can already call: the connection keeps its calls until it has started.
        _ = OpenAsync(connection, other);
        return connection;
    }

    internal ValueTask CloseAsync()
    {
        JsonRpcConnection? connection;
        lock (_gate)
        {
            _isClosed = true;
            connection = _connection;
        }
        return connection?.CloseAsync() ?? ValueTask.CompletedTask;
    }

    private async Task OpenAsync(JsonRpcConnection connection, OwnedFd other)
    {
        using (other)
        {
            try
            {
                // The calls leave only when somebody will read them. Until then, they have certainly not run.
                await open(contract, other).ConfigureAwait(false);
                connection.Start();
            }
            catch (Exception)
            {
                // The calls ask for a connection once more, and the one who knows the service tells why it is gone.
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }
}
