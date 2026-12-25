// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.Services;

/// <summary>
/// The side of an app that answers System: it is ready with its start, and tells the app when it has to stop. The code of the app runs on its own threads and never on the loop.
/// </summary>
/// <remarks>Everything runs on the loop, except what is marked.</remarks>
internal sealed class AppHost(ServiceLoop loop, IJsonRpcTransport control, ServicePlatform platform) : ProcessHost(loop, control, platform)
{
    private readonly TaskCompletionSource<MelodyClient> _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _id = "app";
    private bool _hasStopped;
    private bool _isDisposed;
    private volatile bool _isStopWanted;

    /// <summary>Gets whether the token was cancelled because System wants the app to end, or is gone. The end of the client cancels it too. From any thread.</summary>
    internal bool IsStopWanted => _isStopWanted;

    internal override string Id => _id;

    private protected override bool HasStopped => _hasStopped;

    /// <summary>Begins to listen to System, and waits for the start. From any thread.</summary>
    /// <exception cref="InvalidOperationException">System is gone.</exception>
    internal async Task<MelodyClient> ConnectAsync()
    {
        Start();
        if (await Task.WhenAny(_started.Task, Ended).ConfigureAwait(false) == Ended && !_started.Task.IsCompleted)
        {
            Loop.Stop();
            throw new InvalidOperationException("The app was not started.", await Ended.ConfigureAwait(false));
        }
        return await _started.Task.ConfigureAwait(false);
    }

    public override Task StartAsync(StartInfo info, CancellationToken cancellationToken)
    {
        if (_started.Task.IsCompleted || IsEnding || _hasStopped) throw RefuseStart(info);
        _id = info.Id;
        Take(info);
        _started.SetResult(Client);
        return Task.CompletedTask;
    }

    public override Task<SettingProblem[]> CheckSettingsAsync(string group, string values, CancellationToken cancellationToken) => throw HasNoSettings();

    public override Task<string> ReplaceSettingsAsync(string group, string values, CancellationToken cancellationToken) => throw HasNoSettings();

    public override Task<string?> UseSettingsAsync(string group, string values, CancellationToken cancellationToken) => throw HasNoSettings();

    public override async Task AcceptAsync(string contract, int version, ServiceCaller caller, OwnedFd connection, CancellationToken cancellationToken)
    {
        var client = new JsonRpcConnection(Platform.CreateTransport(Loop, connection, maxAttachments: 0), new JsonRpcOptions { Context = Loop, IsTracingEnabled = false });
        await client.CloseAsync(new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The app '{Id}' offers no contract."));
    }

    /// <summary>Tells the app to stop. Its connections go on, because it can still save something, and System waits for the end of the process.</summary>
    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _hasStopped = true;
        CancelStopping();
        return Task.CompletedTask;
    }

    private JsonRpcException HasNoSettings() => new(JsonRpcErrorCodes.NotFound, $"The app '{Id}' has no settings.");

    internal override string DescribeMissing(Type type, JsonRpcContractInfo contract) => Platform.DescribeMissing(Id, isApp: true, type, contract);

    /// <summary>The app needs its connections no longer. From any thread, also more than once.</summary>
    internal override async ValueTask DisposeClientAsync()
    {
        if (Loop.IsCurrent) throw new InvalidOperationException("The thread that answers System cannot wait for its own end.");
        try
        {
            await Loop.InvokeAsync(() =>
            {
                _hasStopped = true;
                _isDisposed = true;
                return EndAsync(null, null);
            }).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (Loop.HasEnded)
        {
            // It was already disposed.
        }
        await Ended.ConfigureAwait(false);
        Loop.Stop();
        await Loop.Ended.ConfigureAwait(false);
    }

    /// <summary>On the thread pool, because what waits for the token is code of the app, which must not hold the loop.</summary>
    private protected override void CancelStopping()
    {
        if (!_isDisposed) _isStopWanted = true;
        _ = Task.Run(base.CancelStopping);
    }
}
