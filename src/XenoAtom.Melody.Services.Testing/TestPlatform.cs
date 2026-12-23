// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services.Testing;

/// <summary>One process of the service in a <see cref="TestMachine"/>, or the machine itself.</summary>
/// <param name="descriptors">The descriptors of the machine.</param>
/// <param name="output">Where the messages go.</param>
/// <param name="time">The clock, or <see langword="null"/>.</param>
/// <param name="create">Creates the service, or <see langword="null"/>.</param>
internal sealed class TestPlatform(TestDescriptors descriptors, TestOutput output, TimeProvider? time, Func<ServiceContext, object>? create = null) : ServicePlatform
{
    private readonly Lock _gate = new();
    private readonly List<IJsonRpcTransport> _transports = [];

    internal override TimeProvider GetTime(ServiceLoop loop) => time is null ? loop.Time : new TestTime(loop, time);

    internal override object CreateService(MelodyServiceInfo service, ServiceContext context) => create?.Invoke(context) ?? service.CreateService(context);

    internal override IJsonRpcTransport CreateTransport(ServiceLoop loop, OwnedFd connection, int maxAttachments) => Add(descriptors.Take(connection));

    internal override (IJsonRpcTransport Own, OwnedFd Other) CreatePair(ServiceLoop loop, int maxAttachments)
    {
        (IJsonRpcTransport own, OwnedFd other) = descriptors.CreatePair(maxAttachments);
        return (Add(own), other);
    }

    internal override void Report(string service, LogLevel level, string message, Exception? exception = null) => output.Write(level, service, message, exception?.ToString());

    internal override string DescribeMissing(string id, bool isApp, Type type, JsonRpcContractInfo contract) =>
        $"The machine has no {type.Name}, which '{id}' needs. Give it an object that implements it: {nameof(TestMachine)}.{nameof(TestMachine.StartAsync)}<…>(provide: new Fake{type.Name.TrimStart('I')}()).";

    /// <summary>Ends all connections without a word, as the kernel does after a crash.</summary>
    internal async Task CrashAsync()
    {
        IJsonRpcTransport[] transports;
        lock (_gate)
        {
            transports = [.. _transports];
            _transports.Clear();
        }
        foreach (IJsonRpcTransport transport in transports) await transport.DisposeAsync();
    }

    private IJsonRpcTransport Add(IJsonRpcTransport transport)
    {
        lock (_gate) _transports.Add(transport);
        return transport;
    }
}
