// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Tool;

/// <summary>
/// The command <c>melody run</c>: it deploys a service or an app, and shows what it writes until Ctrl+C, or until the app ends. The SDK calls it for <c>dotnet run</c>. <c>dotnet watch</c> calls it for each
/// process of the service that it wants, and ends it with Ctrl+C before the next one.
/// </summary>
internal sealed class ServiceRun
{
    /// <summary>How long <c>dotnet watch</c> needs at most to build the next version and to start this command again. When it ends itself, the installed version is back after this time.</summary>
    private static readonly TimeSpan s_untilNextVersion = TimeSpan.FromSeconds(15);

    /// <summary>How long a developer can look for a mistake before the installed version is back.</summary>
    private static readonly TimeSpan s_untilNextChange = TimeSpan.FromMinutes(10);

    /// <summary>How long this command takes to leave. <c>dotnet watch</c> kills it after 5 seconds.</summary>
    private static readonly TimeSpan s_maxLeave = TimeSpan.FromSeconds(3);

    /// <summary>How long the log can need to store what a process has written before its end.</summary>
    private static readonly TimeSpan s_lastMessages = TimeSpan.FromMilliseconds(500);

    private static readonly TimeSpan s_maxBusy = TimeSpan.FromSeconds(60), s_busyDelay = TimeSpan.FromMilliseconds(250), s_maxFailureDelay = TimeSpan.FromSeconds(2);

    private readonly ToolRun _run;
    private readonly MelodyDevice _device;
    private readonly string _folder;
    private readonly string _service;
    private readonly bool _isApp;
    private readonly DotnetWatch? _watch;

    /// <summary>The number of the deployment, once it has begun.</summary>
    private volatile int _deployment;

    /// <summary>The messages that a person has seen before the end of the deployment, or <see langword="null"/> after it.</summary>
    private volatile HashSet<long>? _shown = [];

    private ServiceRun(ToolRun run, MelodyDevice device, string folder, ServiceManifest manifest, DotnetWatch? watch) =>
        (_run, _device, _folder, _service, _isApp, _watch) = (run, device, folder, manifest.Id, manifest.Kind == ServiceKind.App, watch);

    /// <summary>Runs the command.</summary>
    /// <param name="run">The run of the command, whose cancellation is Ctrl+C.</param>
    /// <param name="assembly">The path of the assembly of the service, in the output of its build.</param>
    /// <returns>The exit code. <c>dotnet watch</c> does not care: it waits for the next change of a file.</returns>
    public static async Task<int> RunAsync(ToolRun run, string assembly)
    {
        DotnetWatch? watch = DotnetWatch.Find(Environment.GetEnvironmentVariable);
        string folder = Path.GetDirectoryName(Path.GetFullPath(assembly))!;
        ServiceManifest manifest = MelodyDevice.ReadManifest(folder);
        MelodyDevice device = await run.ConnectAsync();
        LogPosition last = await device.GetLogPositionAsync(run.CancellationToken);
        var command = new ServiceRun(run, device, folder, manifest, watch);

        // Before the deployment: the service waits for it, and starts only then.
        await using HotReloadLink? link = watch is { HasHotReload: true } ? HotReloadLink.Start(device, manifest.Id, watch.EndPoint) : null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(run.CancellationToken);
        Task log = command.ShowLogAsync(last, stop.Token);
        try
        {
            return await command.RunAsync(log, link, stop);
        }
        finally
        {
            await stop.CancelAsync();
            await log.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<int> RunAsync(Task log, HotReloadLink? link, CancellationTokenSource stop)
    {
        var stopped = new TaskCompletionSource();
        using CancellationTokenRegistration registration = _run.CancellationToken.Register(stopped.SetResult);

        // Not even Ctrl+C ends the deployment: it would go on in the machine, and nobody would remove the service. `dotnet watch` does not wait for its end, but the machine then does the rest.
        var begun = new TaskCompletionSource();
        Task<DeploymentState> deploying = DeployAsync(begun);
        if (_watch is not null && await Task.WhenAny(deploying, Task.WhenAll(stopped.Task, begun.Task)) != deploying) return await LeaveAsync(s_untilNextVersion);
        DeploymentState state = await deploying;
        if (state.Result != DeploymentResult.Done)
        {
            await StopLogAsync();
            if (!_run.Options.IsJson) state = state with { Messages = [.. state.Messages.Where(message => !_shown!.Contains(message.Id))] };
            int result = MelodyTool.WriteDeployment(_run, state);
            if (_watch is not null) await LeaveAsync(s_untilNextChange); // The version before this one can be from the PC too.
            return result;
        }

        _shown = null;
        Task end = _isApp ? _device.WaitUntilStoppedAsync(_service, stop.Token) : Task.Delay(Timeout.Infinite, stop.Token); // A service has no end.
        try
        {
            if (link is not null)
            {
                if (!link.Connected.IsCompleted) return await FailAsync(link.Ended.IsCompleted ? await link.Ended : "its agent has not connected in time");
                if (await Task.WhenAny(stopped.Task, log, end, link.Ended) == link.Ended)
                {
                    // System sees the end of a process a little later than that of its connections.
                    string? reason = await link.Ended;
                    if (reason is null && _isApp) await Task.WhenAny(stopped.Task, end, Task.Delay(s_maxFailureDelay, stop.Token));
                    if (!stopped.Task.IsCompleted && !end.IsCompleted) return await FailAsync(reason);
                }
            }
            else
            {
                await Task.WhenAny(stopped.Task, log, end);
            }
            if (!stopped.Task.IsCompleted)
            {
                await await Task.WhenAny(log, end); // The log tells why it cannot go on.
                await Task.WhenAny(stopped.Task, Task.Delay(s_lastMessages, stop.Token));
            }
        }
        finally
        {
            await StopLogAsync();
            await end.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        string? failure = null;
        if (end.IsCompletedSuccessfully)
        {
            failure = (await _device.Open<IServices>().ExplainAsync(_service)).LastFailure;
            _run.Tell(failure is null ? $"{_service} has ended." : $"{_service} has failed: {ToolText.Clean(failure)}");
        }
        int exitCode = failure is null ? 0 : 1;
        if (_watch is not null)
        {
            await LeaveAsync(stopped.Task.IsCompleted ? s_untilNextVersion : s_untilNextChange);
            return exitCode;
        }

        try
        {
            state = await _device.UndeployAsync(_deployment);
        }
        catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound)
        {
            // Somebody else has deployed another version meanwhile, or has removed this one.
            await _device.ReleaseAsync();
            _run.Tell($"The version of {_service} from here is not on the machine any more, so nothing was removed.");
            return exitCode;
        }
        await _device.ReleaseAsync();
        if (state.Result != DeploymentResult.Done) return MelodyTool.WriteDeployment(_run, state);
        _run.Tell($"The installed version of {_service} is back.");
        return exitCode;

        async Task StopLogAsync()
        {
            await stop.CancelAsync();
            await log.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task<DeploymentState> DeployAsync(TaskCompletionSource begun)
    {
        var options = new DevelopmentOptions { HotReload = _watch?.Agent };
        Action<DeploymentState> tell = MelodyTool.TellDeployment(_run);
        long start = TimeProvider.System.GetTimestamp();
        for (int i = 0; ; i++)
        {
            try
            {
                return await _device.DeployAsync(_folder, options, state =>
                {
                    _deployment = state.Id;
                    begun.TrySetResult();
                    tell(state);
                });
            }
            catch (JsonRpcException exception) when (_watch is not null && exception.Code == DeployErrorCodes.Busy && TimeProvider.System.GetElapsedTime(start) < s_maxBusy)
            {
                // `dotnet watch` would wait for the next change of a file.
                if (i == 0) _run.Tell(ToolText.Clean(exception.Message));
                await Task.Delay(s_busyDelay, _run.CancellationToken);
            }
        }
    }

    private async Task ShowLogAsync(LogPosition last, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (LogEntry entry in _device.FollowServiceAsync(_service, last, cancellationToken))
            {
                _run.Write(entry, ToolJson.Lines.LogEntry, ToolText.Format);
                _shown?.Add(entry.Id);
            }
        }
        catch (Exception exception) when (cancellationToken.IsCancellationRequested && exception is OperationCanceledException or JsonRpcException { Code: JsonRpcErrorCodes.Cancelled })
        {
            // Nobody reads it any more.
        }
    }

    /// <summary>Hot Reload does not work, or not any more. <c>dotnet watch</c> could not change the service, so this command ends, and the next change of a file starts it again.</summary>
    /// <param name="reason">Why it does not work, or <see langword="null"/> when the process of the service has ended.</param>
    private async Task<int> FailAsync(string? reason)
    {
        if (reason is null)
        {
            string? failure = await FindFailureAsync();
            _run.Tell(ToolText.Clean($"The process of {_service} has ended{(failure is null ? "." : $": {failure}")} The next one runs without Hot Reload."));
        }
        else
        {
            _run.Tell(ToolText.Clean($"{_service} runs without Hot Reload: {reason.TrimEnd('.')}."));
        }
        await LeaveAsync(s_untilNextChange);
        return 1;
    }

    /// <summary>Gets why the process has ended. System sees the end of a process a little later than that of its connections.</summary>
    private async Task<string?> FindFailureAsync()
    {
        long start = TimeProvider.System.GetTimestamp();
        while (!_run.CancellationToken.IsCancellationRequested && TimeProvider.System.GetElapsedTime(start) < s_maxFailureDelay)
        {
            try
            {
                if ((await _device.Open<IServices>().ExplainAsync(_service, _run.CancellationToken)).LastFailure is { } failure) return failure;
                await Task.Delay(100, _run.CancellationToken);
            }
            catch (Exception exception) when (exception is JsonRpcException or OperationCanceledException)
            {
                break;
            }
        }
        return null;
    }

    /// <summary>Lets the machine bring the installed version back, because nobody knows whether another version comes, and lets others use the machine.</summary>
    private async Task<int> LeaveAsync(TimeSpan time)
    {
        using var timeout = new CancellationTokenSource(s_maxLeave);
        try
        {
            await _device.UndeployLaterAsync(_deployment, time, timeout.Token);
            _run.Tell($"The installed version of {_service} is back in {(time.TotalMinutes >= 1 ? $"{time.TotalMinutes:0} minutes" : $"{time.TotalSeconds:0} seconds")}, unless another one is deployed.");
        }
        catch (Exception exception) when (exception is JsonRpcException or OperationCanceledException)
        {
            // Then it is the installed version already, or one that somebody else has deployed meanwhile.
            if (exception is not JsonRpcException { Code: JsonRpcErrorCodes.NotFound }) _run.Tell($"{_service} stays as it is: {ToolText.Clean(exception.Message)} 'melody undeploy {_service}' brings the installed version back.");
        }
        try
        {
            await _device.ReleaseAsync(timeout.Token);
        }
        catch (Exception exception) when (exception is JsonRpcException or OperationCanceledException)
        {
            // It ends by itself.
        }
        return 0;
    }
}
