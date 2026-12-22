// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>A contract for the tests of connections.</summary>
[MelodyContract("test.echo", 1, Json = typeof(EchoJson))]
public interface IEcho
{
    Task<string> EchoAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Ends when the service allows it.</summary>
    Task<string> WaitAsync(string text, CancellationToken cancellationToken = default);

    [RequiresPermission("secret", PermissionLevel.Sensitive)]
    Task<string> GetSecretAsync(CancellationToken cancellationToken = default);
}

[JsonSerializable(typeof(string))]
public sealed partial class EchoJson : JsonSerializerContext;

internal sealed class Echo : IEcho
{
    internal List<string> Received { get; } = [];

    internal TaskCompletionSource WaitStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<string> EchoAsync(string text, CancellationToken cancellationToken)
    {
        Received.Add(text);
        return Task.FromResult(text);
    }

    public async Task<string> WaitAsync(string text, CancellationToken cancellationToken)
    {
        Received.Add(text);
        WaitStarted.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return text;
    }

    public Task<string> GetSecretAsync(CancellationToken cancellationToken) => Task.FromResult($"for {ServiceCaller.Current.Component}");
}
