// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Threading.Channels;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Calls the services of a machine from the PC, over a serial port that all connections share. <c>RpcPort</c> in System is the other side.
/// </summary>
/// <param name="connectAsync">Connects with the port of QEMU.</param>
/// <param name="throwIfEnded">Fails with the end of the console when the machine has ended.</param>
/// <param name="deadline">How long a call waits, when its method does not say it. A call can come before System runs.</param>
internal sealed class VmRpc(Func<CancellationToken, Task<Stream>> connectAsync, Action throwIfEnded, TimeSpan deadline) : IAsyncDisposable
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _writing = new(1);

    // Under the lock.
    private readonly Lock _gate = new();
    private readonly Dictionary<uint, VmTransport> _transports = [];
    private readonly Dictionary<JsonRpcContractInfo, Provider> _providers = [];
    private TaskCompletionSource _isUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private uint _session;
    private uint _lastNumber;
    private Task? _reading;
    private Stream? _stream;

    /// <summary>Gets a client. The first call connects it, and it goes on after System or the service has started again.</summary>
    internal T Open<T>() where T : class
    {
        JsonRpcContractInfo<T> contract = JsonRpcContract<T>.Info;
        lock (_gate)
        {
            if (!_providers.TryGetValue(contract, out Provider? provider)) _providers.Add(contract, provider = new Provider(this, contract));
            _reading ??= Task.Run(ReadAsync);
            return contract.CreateClient(provider);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        Task? reading;
        lock (_gate) reading = _reading;
        if (reading is not null) await reading;
    }

    /// <summary>The connection for one contract, as long as it lives, then the next one.</summary>
    private sealed class Provider(VmRpc rpc, JsonRpcContractInfo contract) : IJsonRpcConnectionProvider
    {
        private readonly Lock _gate = new();
        private JsonRpcConnection? _connection;

        public JsonRpcConnection GetConnection()
        {
            lock (_gate)
            {
                if (_connection is { Closed.IsCancellationRequested: false }) return _connection;
                rpc.VerifyIsRunning();
                _connection = new JsonRpcConnection(new VmTransport(rpc, $"{contract.Name} {contract.Version}"), new JsonRpcOptions { Deadline = rpc.Deadline, IsTracingEnabled = false });
                _connection.Start();
                return _connection;
            }
        }
    }

    /// <summary>One connection. System learns about it with the first message.</summary>
    private sealed class VmTransport(VmRpc rpc, string contract) : IJsonRpcTransport
    {
        private readonly Channel<byte[]> _received = Channel.CreateUnbounded<byte[]>();

        internal string Contract => contract;

        /// <summary>Gets or sets its number, or 0 before the first message.</summary>
        internal uint Number { get; set; }

        /// <summary>Whether it takes no more messages.</summary>
        internal bool HasEnded { get; private set; }

        public int MaxAttachments => 0;

        public ValueTask SendAsync(JsonRpcMessage message, CancellationToken cancellationToken) => new(rpc.SendAsync(this, message.Json, cancellationToken));

        public async ValueTask<JsonRpcMessage?> ReceiveAsync(int maxBytes, CancellationToken cancellationToken)
        {
            while (await _received.Reader.WaitToReadAsync(cancellationToken))
            {
                if (_received.Reader.TryRead(out byte[]? message)) return new JsonRpcMessage(message);
            }
            return null;
        }

        public ValueTask DisposeAsync()
        {
            End();
            return new ValueTask(rpc.CloseAsync(this));
        }

        internal void Receive(byte[] message) => _received.Writer.TryWrite(message);

        internal void End()
        {
            HasEnded = true;
            _received.Writer.TryComplete();
        }
    }

    private TimeSpan Deadline => deadline;

    private void VerifyIsRunning()
    {
        throwIfEnded();
        ObjectDisposedException.ThrowIf(_stopping.IsCancellationRequested, this);
    }

    private async Task SendAsync(VmTransport transport, ReadOnlyMemory<byte> json, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task isUp;
            lock (_gate) isUp = _isUp.Task;
            await isUp.WaitAsync(cancellationToken);

            await _writing.WaitAsync(cancellationToken);
            try
            {
                bool isNew;
                lock (_gate)
                {
                    if (!_isUp.Task.IsCompletedSuccessfully) continue;
                    if (transport.HasEnded) throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The connection is closed.");
                    isNew = transport.Number == 0;
                    if (isNew) _transports.Add(transport.Number = ++_lastNumber, transport);
                }

                // Half of a frame would disturb all connections, so nothing ends a write that has begun, except the end of the machine.
                if (isNew) await _stream!.WriteAsync(RpcPortReader.Encode(RpcPortFrameKind.Open, transport.Number, Encoding.UTF8.GetBytes(transport.Contract)), _stopping.Token);
                await _stream!.WriteAsync(RpcPortReader.Encode(RpcPortFrameKind.Message, transport.Number, json.Span), _stopping.Token);
                return;
            }
            finally
            {
                _writing.Release();
            }
        }
    }

    private async Task CloseAsync(VmTransport transport)
    {
        lock (_gate)
        {
            // Without a number, or after the end of its session, System does not know it.
            if (!_transports.Remove(transport.Number)) return;
        }
        try
        {
            await WriteAsync(RpcPortFrameKind.Close, transport.Number);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // The machine has ended.
        }
    }

    private async Task WriteAsync(RpcPortFrameKind kind, uint number)
    {
        await _writing.WaitAsync(_stopping.Token);
        try
        {
            await _stream!.WriteAsync(RpcPortReader.Encode(kind, number), _stopping.Token);
        }
        finally
        {
            _writing.Release();
        }
    }

    private async Task ReadAsync()
    {
        try
        {
            await using Stream stream = await connectAsync(_stopping.Token);
            _stream = stream;
            await WriteAsync(RpcPortFrameKind.Session, ++_session);

            var reader = new RpcPortReader();
            while (true)
            {
                int count = await stream.ReadAsync(reader.GetFreeBuffer(), _stopping.Token);
                if (count == 0) throw new IOException("The machine has closed the port.");
                reader.Advance(count);
                while (reader.TryRead(out RpcPortFrame frame)) await HandleAsync(frame);
            }
        }
        catch (Exception exception)
        {
            var failure = new JsonRpcException(JsonRpcErrorCodes.Unavailable, $"The machine cannot be called: {exception.Message}", exception);
            EndSession();
            lock (_gate) _isUp.TrySetException(failure);
            _ = _isUp.Task.Exception; // It is observed, also when nobody calls anymore.
        }
    }

    private async Task HandleAsync(RpcPortFrame frame)
    {
        VmTransport? transport;
        switch (frame.Kind)
        {
            case RpcPortFrameKind.Session when frame.Number == 0:
                // System has started, now or before the PC was there. Its answer to this number separates what was sent to the one before.
                EndSession();
                await WriteAsync(RpcPortFrameKind.Session, ++_session);
                break;
            case RpcPortFrameKind.Session when frame.Number == _session:
                lock (_gate) _isUp.TrySetResult();
                break;
            case RpcPortFrameKind.Message:
                lock (_gate) _transports.TryGetValue(frame.Number, out transport);
                transport?.Receive(frame.Content.ToArray());
                break;
            case RpcPortFrameKind.Close:
                lock (_gate) _transports.Remove(frame.Number, out transport);
                transport?.End();
                break;
        }
    }

    private void EndSession()
    {
        VmTransport[] transports;
        lock (_gate)
        {
            if (_isUp.Task.IsCompleted) _isUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
            transports = [.. _transports.Values];
            _transports.Clear();
        }
        foreach (VmTransport transport in transports) transport.End();
    }
}
