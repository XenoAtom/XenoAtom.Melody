// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>A contract of another service of the machine.</summary>
[MelodyContract("test.echo", 1, Json = typeof(EchoJson), MaxAttachments = 1)]
public interface IEcho
{
    [Idempotent]
    Task<string> EchoAsync(string text, CancellationToken cancellationToken = default);

    IAsyncEnumerable<int> CountAsync(int count, CancellationToken cancellationToken = default);

    [Idempotent]
    Task<OwnedFd> OpenAsync(CancellationToken cancellationToken = default);

    Task<string> UseAsync(OwnedFd file, CancellationToken cancellationToken = default);

    /// <summary>Ends the connection of the caller with a reason.</summary>
    Task EndAsync(CancellationToken cancellationToken = default);
}

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
public sealed partial class EchoJson : JsonSerializerContext;

internal sealed class Echo : IEcho
{
    /// <summary>Gets how many descriptors <see cref="OpenAsync"/> has given out that nobody has closed.</summary>
    internal int OpenFiles;

    /// <summary>Gets for whom <see cref="EchoAsync"/> was called last.</summary>
    internal RelayedPc? Pc { get; private set; }

    public Task<string> EchoAsync(string text, CancellationToken cancellationToken)
    {
        Pc = ServiceCaller.Current.Pc;
        return Task.FromResult(text);
    }

    public async IAsyncEnumerable<int> CountAsync(int count, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (int i = 0; i < count; i++)
        {
            if (i > 0) await Task.Yield();
            yield return i;
        }
    }

    public Task<OwnedFd> OpenAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref OpenFiles);
        return Task.FromResult(OwnedFd.CreateForTesting(1234, _ => Interlocked.Decrement(ref OpenFiles)));
    }

    public Task<string> UseAsync(OwnedFd file, CancellationToken cancellationToken) => Task.FromResult("used");

    public Task EndAsync(CancellationToken cancellationToken)
    {
        _ = JsonRpcConnection.Current!.CloseAsync(new JsonRpcException(JsonRpcErrorCodes.Exhausted, "This client asks too much.")).AsTask();
        return Task.Delay(Timeout.Infinite, cancellationToken);
    }
}
