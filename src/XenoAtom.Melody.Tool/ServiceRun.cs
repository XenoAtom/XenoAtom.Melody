// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>
/// The command <c>melody run</c>: it deploys a service, and shows what it writes until Ctrl+C. The SDK calls it for <c>dotnet run</c>. <c>dotnet watch</c> calls it for each process of the service that it wants,
/// and ends it with Ctrl+C before the next one.
/// </summary>
internal sealed class ServiceRun
{
    /// <summary>How long <c>dotnet watch</c> needs at most to build the next version and to start this command again. When it ends itself, the installed version is back after this time.</summary>
    private static readonly TimeSpan s_untilNextVersion = TimeSpan.FromSeconds(15);

    /// <summary>How long a developer can look for a mistake before the installed version is back.</summary>
    private static readonly TimeSpan s_untilNextChange = TimeSpan.FromMinutes(10);

    /// <summary>How long this command takes to leave. <c>dotnet watch</c> kills it after 5 seconds.</summary>
    private static readonly TimeSpan s_maxLeave = TimeSpan.FromSeconds(3);

    private static readonly TimeSpan s_maxBusy = TimeSpan.FromSeconds(60), s_busyDelay = TimeSpan.FromMilliseconds(250), s_maxFailureDelay = TimeSpan.FromSeconds(2);

    private readonly ToolRun _run;
    private readonly MelodyDevice _device;
    private readonly string _folder;
    private readonly string _service;
    private readonly DotnetWatch? _watch;

    /// <summary>The messages that a person has seen before the end of the deployment, or <see langword="null"/> after it.</summary>
    private volatile HashSet<long>? _shown = [];

    private ServiceRun(ToolRun run, MelodyDevice device, string folder, string service, DotnetWatch? watch) => (_run, _device, _folder, _service, _watch) = (run, device, folder, service, watch);

    /// <summary>Runs the command.</summary>
    /// <param name="run">The run of the command, whose cancellation is Ctrl+C.</param>
    /// <param name="assembly">The path of the assembly of the service, in the output of its build.</param>
    /// <returns>The exit code. <c>dotnet watch</c> does not care: it waits for the next change of a file.</returns>
    public static async Task<int> RunAsync(ToolRun run, string assembly)
    {
        DotnetWatch? watch = DotnetWatch.Find(Environment.GetEnvironmentVariable);
        string folder = Path.GetDirectoryName(Path.GetFullPath(assembly))!;
        string service = MelodyDevice.GetServiceId(folder);
        MelodyDevice device = await run.ConnectAsync();
        LogPosition last = await device.GetLogPositionAsync(run.CancellationToken);
        var command = new ServiceRun(run, device, folder, service, watch);

        // Before the deployment: the service waits for it, and starts only then.
        await using HotReloadLink? link = watch is { HasHotReload: true } ? HotReloadLink.Start(device, service, watch.EndPoint) : null;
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
            await stop.CancelAsync();
            await log.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (!_run.Options.IsJson) state = state with { Messages = [.. state.Messages.Where(message => !_shown!.Contains(message.Id))] };
            int exitCode = MelodyTool.WriteDeployment(_run, state);
            if (_watch is not null) await LeaveAsync(s_untilNextChange); // The version before this one can be from the PC too.
            return exitCode;
        }

        _shown = null;
        if (link is not null)
        {
            if (!link.Connected.IsCompleted) return await FailAsync(link.Ended.IsCompleted ? await link.Ended : "its agent has not connected in time");
            if (await Task.WhenAny(stopped.Task, log, link.Ended) == link.Ended) return await FailAsync(await link.Ended);
        }
        else
        {
            await Task.WhenAny(stopped.Task, log);
        }
        if (!stopped.Task.IsCompleted) await log; // It tells why it has ended.
        if (_watch is not null) return await LeaveAsync(s_untilNextVersion);

        state = await _device.UndeployAsync(_service);
        await _device.ReleaseAsync();
        if (state.Result != DeploymentResult.Done) return MelodyTool.WriteDeployment(_run, state);
        _run.Tell($"The installed version of {_service} is back.");
        return 0;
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
            await _device.UndeployLaterAsync(_service, time, timeout.Token);
            _run.Tell($"The installed version of {_service} is back in {(time.TotalMinutes >= 1 ? $"{time.TotalMinutes:0} minutes" : $"{time.TotalSeconds:0} seconds")}, unless another one is deployed.");
        }
        catch (Exception exception) when (exception is JsonRpcException or OperationCanceledException)
        {
            // It is the installed version when nothing was deployed.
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
