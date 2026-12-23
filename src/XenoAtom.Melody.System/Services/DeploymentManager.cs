// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Replaces a service or System while the machine runs, and goes back when the new version does not work. It has no Linux call: <see cref="DeploymentStorage"/> has the files, and
/// <see cref="IDeploymentMachine"/> the rest.
/// </summary>
/// <remarks>
/// <para>Everything runs on the loop of the manager, except the copy of files. A deployment goes on without the connection of the one who started it.</para>
/// <para>It is created after the manager, whose plan is then the installed one, and before anything else that reacts to <see cref="ServiceManager.Changed"/> by ending System.</para>
/// </remarks>
internal sealed partial class DeploymentManager : IDeploy
{
    /// <summary>How long the new version has until it is ready.</summary>
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long it must not fail after that.</summary>
    internal static readonly TimeSpan WatchTime = TimeSpan.FromSeconds(3);

    /// <summary>How long the PC has to come back, from the moment when the new version is ready.</summary>
    internal static readonly TimeSpan ConfirmTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How many deployments System remembers.</summary>
    internal const int MaxDeployments = 20;

    private const int MaxMessageBytes = 16 * 1024;
    private const int MaxListBytes = 48 * 1024;
    private const int MaxErrorLength = 4000;

    /// <summary>The time for the log and for the crash reports. Without them, the result of the deployment still counts.</summary>
    private static readonly TimeSpan s_questionTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Without one of these services, no PC reaches the machine.</summary>
    private static readonly string[] s_doors = ["melody.network", "melody.devlink"];

    private static readonly Logger Log = LogManager.GetLogger("deploy");

    private readonly ServiceManager _manager;
    private readonly DeploymentStorage _storage;
    private readonly IDeploymentMachine _machine;
    private readonly TimeProvider _time;
    private readonly DeploymentPlan _installed;
    private readonly ServiceDevelopment _development;

    // The latest one at the end.
    private readonly List<Deployment> _deployments = [];
    private Deployment? _running;

    // The disk from which the other copy of the system is written.
    private string? _updateDisk;

    /// <summary>Creates the object. On the loop, or before the loop has something to do.</summary>
    /// <param name="manager">The services. Its plan has to be the one of the image.</param>
    /// <param name="storage">The files.</param>
    /// <param name="machine">The rest of the machine.</param>
    /// <param name="generation">The generation of this System.</param>
    /// <param name="recordFolder">The folder of <see cref="DeploymentRecord"/>, <c>/run/melody</c>.</param>
    /// <param name="time">The clock. Its timestamps count from the start of the kernel, as those of the manager.</param>
    internal DeploymentManager(ServiceManager manager, DeploymentStorage storage, IDeploymentMachine machine, string generation, string recordFolder, TimeProvider time)
    {
        _manager = manager;
        _storage = storage;
        _machine = machine;
        _generation = generation;
        _recordFolder = recordFolder;
        _time = time == TimeProvider.System ? manager.Loop.Time : time;
        _installed = Current;
        _development = new ServiceDevelopment(manager, IsDeployed, _time);
        _record = DeploymentRecord.Read(recordFolder, Uptime);
        manager.Ready += OnReady;
        manager.Down += OnDown;
        manager.Changed += OnChanged;
    }

    /// <summary>Gets why nothing can be deployed, or <see langword="null"/>. What was deployed before is still known then.</summary>
    internal string? Refusal { get; init; }

    private DeploymentPlan Current => new(_manager.Plan, _manager.Policy, null);

    private TimeSpan Uptime => _time.GetElapsedTime(0);

    /// <inheritdoc />
    public Task<int> StartAsync(DeploymentRequest request, CancellationToken cancellationToken = default)
    {
        if (Refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, Refusal);
        ThrowIfBusy();
        if (DeploymentCheck.FindProblem(request, _storage.GetServicesSize(GetUsedFolders())) is { } problem) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, problem);
        if (request.Kind == DeploymentKind.Generation && request.Id == _generation) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The generation '{_generation}' runs already, so there is nothing to deploy.");
        Deployment deployment = Begin(request.Kind, request.Id, request.Owner);
        deployment.Launch = request.Launch;
        _ = RunAsync(deployment, () => request.Kind == DeploymentKind.Service ? DeployServiceAsync(deployment, request) : DeployGenerationAsync(deployment, request));
        return Task.FromResult(deployment.Number);
    }

    /// <inheritdoc />
    public Task<int> RemoveAsync(string service, CancellationToken cancellationToken = default)
    {
        ThrowIfBusy();
        if (!IsDeployed(service))
            throw new JsonRpcException(JsonRpcErrorCodes.NotFound, ServiceName.IsValid(service) ? $"No version of {service} is deployed, so there is nothing to remove." : $"This is not the id of a service. It needs {ServiceName.Rule}.");
        Deployment deployment = Begin(DeploymentKind.Service, service, ServiceCaller.Current.Component);
        _ = RunAsync(deployment, () => RemoveServiceAsync(deployment));
        return Task.FromResult(deployment.Number);
    }

    /// <inheritdoc />
    public Task RestartForDiagnosticsAsync(string service, CancellationToken cancellationToken = default)
    {
        if (Refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, Refusal);
        ThrowIfBusy();
        return _development.RestartAsync(service, ServiceCaller.Current.Component, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<OwnedFd> OpenTunnelAsync(TunnelRequest request, CancellationToken cancellationToken = default)
    {
        if (!ServiceName.IsValid(request.Service)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A tunnel needs the id of a service. It needs {ServiceName.Rule}.");
        return request.Kind switch
        {
            TunnelKind.HotReload => await _development.AcceptHotReloadAsync(request.Service, cancellationToken),
            TunnelKind.Diagnostics => _development.ConnectDiagnostics(request.Service),
            _ => throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"This version of Melody has no tunnel of the kind '{(int)request.Kind}'."),
        };
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<DeploymentState> WatchAsync(int deployment, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (DeploymentState state in Find(deployment).State.WatchAsync(cancellationToken))
        {
            yield return state;
            if (state.Result != DeploymentResult.Running) yield break;
        }
    }

    /// <inheritdoc />
    public Task ConfirmAsync(int deployment, CancellationToken cancellationToken = default)
    {
        Deployment found = Find(deployment);
        if (found.IsGoingBack || found.State.Value.Result == DeploymentResult.Undone)
            throw new JsonRpcException(DeployErrorCodes.Undone, $"Deployment {deployment} of {found.Target} is undone already. {found.State.Value.Error}".TrimEnd());

        // The connection of this call can be one of the old version, which proves nothing.
        if (!found.IsReady && found.State.Value.Result == DeploymentResult.Running)
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The new version of {found.Target} is not ready yet. Confirm it when deployment {deployment} has the step '{ConfirmingStep}', over a new connection.");
        found.Confirmed.TrySetResult();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<DeploymentState[]> ListAsync(CancellationToken cancellationToken = default)
    {
        var states = new List<DeploymentState>();
        int bytes = 0;
        foreach (Deployment deployment in _deployments.AsEnumerable().Reverse())
        {
            // An answer has a limit, and an error can be long.
            DeploymentState state = deployment.State.Value with { Messages = [] };
            bytes += JsonSerializer.SerializeToUtf8Bytes(state, DeployJson.Default.DeploymentState).Length;
            if (bytes > MaxListBytes && states.Count > 0) break;
            states.Add(state);
        }
        return Task.FromResult(states.ToArray());
    }

    /// <inheritdoc />
    public async Task<DiskUpdate> UpdateFromDiskAsync(string disk, string? extraArguments, CancellationToken cancellationToken = default)
    {
        if (Refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, Refusal);
        ThrowIfBusy();
        if (string.IsNullOrWhiteSpace(disk)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "An update needs the disk with the new version, such as /dev/vdb.");
        string caller = ServiceCaller.Current.Component;
        Log.Info($"The update from {disk} by {caller} begins.");
        _updateDisk = disk;
        try
        {
            DiskUpdate update = await _machine.UpdateFromDiskAsync(disk, extraArguments, cancellationToken);
            _machine.Reboot();
            return update;
        }
        finally
        {
            _updateDisk = null;
        }
    }

    private Deployment Begin(DeploymentKind kind, string target, string owner)
    {
        var deployment = new Deployment(_record.LastNumber + 1, kind, target, owner);
        TryWriteRecord(_record with { LastNumber = deployment.Number });
        Log.Info($"Deployment {deployment.Number} of {target} by {owner} begins.");
        Add(deployment);
        return _running = deployment;
    }

    private void Add(Deployment deployment)
    {
        _deployments.Add(deployment);
        if (_deployments.Count > MaxDeployments) _deployments.RemoveAt(0);
    }

    /// <summary>Does the work of a deployment. Its end is always seen, whatever happens.</summary>
    /// <param name="deployment">The deployment, which is <see cref="_running"/>.</param>
    /// <param name="work">The work. Its result is why the deployment is undone, or <see langword="null"/>.</param>
    private async Task RunAsync(Deployment deployment, Func<Task<string?>> work)
    {
        string? error;
        try
        {
            error = await work();
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or JsonRpcException)
        {
            error = exception.Message;
        }
        catch (Exception exception)
        {
            // The service may still wait for a change that does not come.
            Use(Current);
            Log.Error(exception, $"Deployment {deployment.Number} of {deployment.Target} has failed in an unexpected way.");
            error = $"System has failed: {exception.Message}";
        }

        deployment.IsGoingBack |= error is not null;
        if (deployment.Kind == DeploymentKind.Service) await _storage.CleanServicesAsync(GetUsedFolders());
        LogEntry[] messages = [];
        string? crashReport = null;
        if (deployment.Since is { } since)
        {
            string component = deployment.Kind == DeploymentKind.Service ? deployment.Target : SystemContracts.Provider;
            messages = GetLatest(await AskAsync(token => _machine.GetMessagesAsync(component, since, token), []), deployment);
            if (error is not null) crashReport = await AskAsync(token => _machine.FindCrashReportAsync(component, since, token), null);
        }

        if (error is null) Log.Info($"Deployment {deployment.Number} of {deployment.Target} is done.");
        else Log.Warn($"Deployment {deployment.Number} of {deployment.Target} is undone: {error}");
        if (error?.Length > MaxErrorLength) error = $"{error.AsSpan(0, MaxErrorLength)}…";

        // First this one, because whoever sees the result can begin the next one.
        _running = null;
        deployment.State.Value = deployment.State.Value with { Result = error is null ? DeploymentResult.Done : DeploymentResult.Undone, NeedsConfirmation = false, Error = error, Messages = messages, CrashReport = crashReport };
        CheckDoors();
    }

    private async Task<T> AskAsync<T>(Func<CancellationToken, Task<T>> ask, T none)
    {
        using var timeout = new CancellationTokenSource(s_questionTimeout, _time);
        try
        {
            return await ask(timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception exception)
        {
            Log.Warn($"The result of a deployment is not complete: {exception.Message}");
            return none;
        }
    }

    /// <summary>Gets the latest messages of the new version, as many as an answer can have. Those of the version from before, which can run again already, do not count.</summary>
    private static LogEntry[] GetLatest(LogEntry[] messages, Deployment deployment)
    {
        int bytes = 0;
        LogEntry[] own = Array.FindAll(messages, message => message.Uptime >= deployment.Since && !(message.Uptime > deployment.Until));
        return [.. own.Reverse().TakeWhile(message => (bytes += JsonSerializer.SerializeToUtf8Bytes(message, LogJson.Default.LogEntry).Length) <= MaxMessageBytes).Reverse()];
    }

    private void ThrowIfBusy()
    {
        if (_running is { } running)
            throw new JsonRpcException(DeployErrorCodes.Busy, $"Deployment {running.Number} of {running.Target} by {running.Owner} runs. Wait until it has ended, which takes a minute at most, and try again.");
        if (_updateDisk is { } disk)
            throw new JsonRpcException(DeployErrorCodes.Busy, $"An update of the system from {disk} runs. The machine restarts when it has worked. Try again after that.");
    }

    private Deployment Find(int number) => _deployments.Find(deployment => deployment.Number == number)
        ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no deployment {number}. System knows the latest {MaxDeployments} since the machine started, and after a new generation only that one.");

    private static void SetStep(Deployment deployment, string step)
    {
        TimeSpan? readyAfter = deployment.ReadyAt - deployment.Since;
        deployment.State.Value = deployment.State.Value with { Result = DeploymentResult.Running, Step = step, NeedsConfirmation = step == ConfirmingStep, Error = null, ReadyAfter = readyAfter };
    }

    /// <summary>Waits for something, but not longer than a time.</summary>
    /// <returns>Whether it has happened.</returns>
    private async Task<bool> WaitAsync(Task task, TimeSpan time)
    {
        if (task.IsCompleted) return true;
        using var cancellation = new CancellationTokenSource();
        await Task.WhenAny(task, Task.Delay(time > TimeSpan.Zero ? time : TimeSpan.Zero, _time, cancellation.Token));
        cancellation.Cancel();

        // The task can have ended in a handler of an event of the manager, and this code goes on inside of it. Whoever changes the services now is ahead of the rest of that handler, and of the others.
        await Task.Yield();
        return task.IsCompleted;
    }

    /// <summary>A deployment, from the request to its result and after it.</summary>
    private sealed class Deployment(int number, DeploymentKind kind, string target, string owner)
    {
        internal readonly int Number = number;
        internal readonly DeploymentKind Kind = kind;
        internal readonly string Target = target;
        internal readonly string Owner = owner;
        internal readonly Watched<DeploymentState> State = new(new DeploymentState(number, kind, target, DeploymentResult.Running, CheckingStep, NeedsConfirmation: false, null, null, [], null, null));

        /// <summary>The PC has reached the machine since the new version is ready.</summary>
        internal readonly TaskCompletionSource Confirmed = new();

        /// <summary>The new version was ready, and has failed once.</summary>
        internal readonly TaskCompletionSource<string> Failed = new();

        /// <summary>The new version was ready, and is not started again.</summary>
        internal readonly TaskCompletionSource<string> Ended = new();

        /// <summary>What the first start of the new version gets, or <see langword="null"/>.</summary>
        internal DevelopmentLaunch? Launch;

        /// <summary>When the new version started, or <see langword="null"/> before that.</summary>
        internal TimeSpan? Since;

        /// <summary>When the new version was stopped again.</summary>
        internal TimeSpan? Until;

        /// <summary>When the new version was ready.</summary>
        internal TimeSpan? ReadyAt;

        /// <summary>It is too late for a confirmation.</summary>
        internal bool IsGoingBack;

        internal bool IsReady => ReadyAt is not null;
    }

    // For people. A later version can have other ones.
    private const string CheckingStep = "checking", StoppingStep = "stopping", StartingStep = "starting", WatchingStep = "watching", ConfirmingStep = "waiting for the PC", UndoingStep = "undoing";
}
