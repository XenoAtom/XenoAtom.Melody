// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Replaces a service, the installed packages or System while the machine runs, and goes back when the new version does not work. It has no Linux call: <see cref="DeploymentStorage"/> has the files, and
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

    /// <summary>The answer to a removal or to a change of settings passes the service that it stops, when this is one of <see cref="s_doors"/>. This is the time for it.</summary>
    internal static readonly TimeSpan AnswerTime = TimeSpan.FromMilliseconds(200);

    /// <summary>Without one of these services, no PC reaches the machine.</summary>
    private static readonly string[] s_doors = ["melody.network", "melody.devlink"];

    /// <summary>Gets whether no PC reaches the machine without a service. So a PC has to confirm each change of it.</summary>
    internal static bool IsDoor(string service) => s_doors.Contains(service);

    private static readonly Logger Log = LogManager.GetLogger("deploy");

    private readonly ServiceManager _manager;
    private readonly DeploymentStorage _storage;
    private readonly IDeploymentMachine _machine;
    private readonly ChangeGate _gate;
    private readonly TimeProvider _time;
    // The image with the installed packages.
    private DeploymentPlan _installed;

    // The latest one at the end.
    private readonly List<Deployment> _deployments = [];

    /// <summary>The number of the deployment that has brought the version of each deployed service. It counts only while <see cref="IsDeployed(string)"/> is true.</summary>
    private readonly Dictionary<string, int> _versions = new(StringComparer.Ordinal);

    // The deployment that has the gate, with its pass.
    private Deployment? _running;
    private ChangeGate.Pass? _pass;

    /// <summary>Creates the object. On the loop, or before the loop has something to do.</summary>
    /// <param name="manager">The services. Its plan has to be the one of the image with the installed packages.</param>
    /// <param name="storage">The files.</param>
    /// <param name="machine">The rest of the machine.</param>
    /// <param name="gate">Lets one change run at a time.</param>
    /// <param name="generation">The generation of this System.</param>
    /// <param name="recordFolder">The folder of <see cref="DeploymentRecord"/>, <c>/run/melody</c>.</param>
    /// <param name="time">The clock. Its timestamps count from the start of the kernel, as those of the manager.</param>
    /// <param name="packages">The installed packages, whose plan the manager has, or <see langword="null"/> when it has the plan of the image alone.</param>
    internal DeploymentManager(ServiceManager manager, DeploymentStorage storage, IDeploymentMachine machine, ChangeGate gate, string generation, string recordFolder, TimeProvider time, PackagePlan? packages = null)
    {
        _manager = manager;
        _storage = storage;
        _machine = machine;
        _gate = gate;
        _generation = generation;
        _recordFolder = recordFolder;
        _time = time == TimeProvider.System ? manager.Loop.Time : time;
        _installed = Current;
        Packages = packages is null ? PackagePlan.FromImage(_installed) : packages with { Installed = _installed };
        _development = new ServiceDevelopment(manager, IsDeployed, _time);
        _record = DeploymentRecord.Read(recordFolder, Uptime);
        manager.Ready += OnReady;
        manager.Down += OnDown;
        manager.Changed += OnChanged;
        gate.Opened += CheckDoors;
    }

    /// <summary>Gets why nothing can be deployed, or <see langword="null"/>. What was deployed before is still known then.</summary>
    internal string? Refusal { get; init; }

    /// <summary>Gets or sets what tells why a service cannot start with diagnostics now, or <see langword="null"/>, see <see cref="SettingsManager.FindDiagnosticsProblemAsync"/>. On the loop.</summary>
    internal Func<string, Task<string?>> FindDiagnosticsProblem { get; set; } = static _ => Task.FromResult<string?>(null);

    /// <summary>Gets the plan that runs: the image, the installed packages and the services deployed from the PC.</summary>
    internal DeploymentPlan Current => new(_manager.Plan, _manager.Policy, null);

    private TimeSpan Uptime => _time.GetElapsedTime(0);

    /// <inheritdoc />
    public async Task<int> StartAsync(DeploymentRequest request, CancellationToken cancellationToken = default)
    {
        if (Refusal is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, Refusal);

        // A request that is wrong ends nothing. The size of the others counts afterwards, because a version that is watched keeps the one before.
        if ((DeploymentCheck.FindProblem(request, 0) ?? FindDoorProblem(request)) is { } mistake) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, mistake);
        await EndWatchAsync(request);
        _gate.ThrowIfBusy(DeployErrorCodes.Busy);
        if (DeploymentCheck.FindProblem(request, _storage.GetServicesSize(GetUsedFolders())) is { } problem) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, problem);
        if (request.Kind == DeploymentKind.Generation && request.Id == _generation) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The generation '{_generation}' runs already, so there is nothing to deploy.");
        Deployment deployment = Begin(request.Kind, request.Id, request.Owner);
        deployment.Launch = request.Launch;
        _ = RunAsync(deployment, () => request.Kind == DeploymentKind.Service ? DeployServiceAsync(deployment, request) : DeployGenerationAsync(deployment, request));
        return deployment.Number;
    }

    /// <inheritdoc />
    public Task<int> RemoveAsync(string service, CancellationToken cancellationToken = default)
    {
        _gate.ThrowIfBusy(DeployErrorCodes.Busy);
        ThrowIfNotDeployed(service);
        Deployment deployment = Begin(DeploymentKind.Service, service, ServiceCaller.Current.Component);
        _ = RunAsync(deployment, async () =>
        {
            if (s_doors.Contains(service)) await Task.Delay(AnswerTime, _time);
            return await RemoveServiceAsync(deployment);
        });
        return Task.FromResult(deployment.Number);
    }

    /// <inheritdoc />
    public Task<int> RemoveDeploymentAsync(int deployment, CancellationToken cancellationToken = default)
    {
        string? service = _versions.FirstOrDefault(version => version.Value == deployment).Key;
        if (service is null || !IsDeployed(service) || _running?.Target == service)
            throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The version of deployment {deployment} is not there any more, or another one of the same service replaces it now. Nothing was removed.");
        return RemoveAsync(service, cancellationToken);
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

    private Deployment Begin(DeploymentKind kind, string target, string owner)
    {
        var deployment = new Deployment(_record.LastNumber + 1, kind, target, owner);
        Enter(deployment, DeployErrorCodes.Busy);
        TryWriteRecord(_record with { LastNumber = deployment.Number });
        Log.Info($"Deployment {deployment.Number} of {target} by {owner} begins.");
        KeepDeployed(target);
        Add(deployment);
        return deployment;
    }

    /// <summary>Takes the gate for a deployment. <see cref="RunAsync"/> gives it back.</summary>
    private void Enter(Deployment deployment, int busyCode)
    {
        _pass = _gate.Enter($"{deployment.Title} by {deployment.Owner} runs. Wait until it has ended, which takes a minute at most, and try again.", busyCode);
        _running = deployment;
        deployment.IsFinishing = false;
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
        DeploymentState result;
        try
        {
            result = await RunUnderGateAsync(deployment, work);
        }
        catch (Exception exception)
        {
            Log.Error(exception, $"{deployment.Title} could not finish.");
            result = deployment.State.Value with { Result = DeploymentResult.Undone, NeedsConfirmation = false, Error = "System could not finish the deployment. Check which version runs." };
        }
        finally
        {
            // Whoever sees the result can begin the next change.
            _running = null;
            _pass!.Dispose();
            _pass = null;
        }
        deployment.State.Value = result;
        deployment.Finished.TrySetResult();
    }

    private async Task<DeploymentState> RunUnderGateAsync(Deployment deployment, Func<Task<string?>> work)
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
            Log.Error(exception, $"{deployment.Title} has failed in an unexpected way.");
            error = $"System has failed: {exception.Message}";
        }

        // The decision is final. A door that fails from here on needs a new recovery when the gate opens.
        deployment.IsFinishing = true;
        deployment.IsGoingBack |= error is not null;
        try
        {
            if (deployment.Kind == DeploymentKind.Service) await _storage.CleanServicesAsync(GetUsedFolders());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The next deployment tries it again.
            Log.Warn($"What is left of earlier versions cannot be deleted: {exception.Message}");
        }
        LogEntry[] messages = [];
        string? crashReport = null;
        if (deployment.Since is { } since)
        {
            string component = deployment.Component ?? (deployment.Kind == DeploymentKind.Service ? deployment.Target : SystemContracts.Provider);
            messages = await AskAsync(async token => GetLatest(await _machine.GetMessagesAsync(component, since, token), deployment), []);
            if (error is not null) crashReport = await AskAsync(token => _machine.FindCrashReportAsync(component, since, token), null);
        }

        if (error is null) Log.Info($"{deployment.Title} is done.");
        else Log.Warn($"{deployment.Title} is undone: {error}");
        if (error?.Length > MaxErrorLength) error = $"{error.AsSpan(0, MaxErrorLength)}…";

        if (error is null && deployment is { Kind: DeploymentKind.Service, Set: null }) _versions[deployment.Target] = deployment.Number;
        return deployment.State.Value with { Result = error is null ? DeploymentResult.Done : DeploymentResult.Undone, NeedsConfirmation = false, Error = error, Messages = messages, CrashReport = crashReport };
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

        /// <summary>The set of installed packages that it applies, or <see langword="null"/> for one service or a generation.</summary>
        internal PackageSet? Set { get; init; }

        /// <summary>Gets the ids of the packages of <see cref="Set"/> that do not run.</summary>
        internal string[] LeftOut { get; init; } = [];

        /// <summary>The services that start with the new version: the target of a deployed service, the changed services of a set.</summary>
        internal string[] Services { get; init; } = kind == DeploymentKind.Service ? [target] : [];

        /// <summary>The services of a set that are not ready yet.</summary>
        internal readonly HashSet<string> Starting = [];

        /// <summary>The service whose messages and crash report come with the result, when it is not the target.</summary>
        internal string? Component;

        /// <summary>The name of the deployment for people.</summary>
        internal string Title => Set is null ? $"Deployment {Number} of {Target}" : $"The change to the set {Number} of installed packages";

        /// <summary>The PC has reached the machine since the new version is ready.</summary>
        internal readonly TaskCompletionSource Confirmed = new();

        /// <summary>The new version was ready, and has failed once: why, or <see langword="null"/> for an app that has ended by itself.</summary>
        internal readonly TaskCompletionSource<string?> Down = new();

        /// <summary>The new version was ready, and is not started again.</summary>
        internal readonly TaskCompletionSource<string> Ended = new();

        /// <summary>The next version waits, so nobody has to watch this one longer.</summary>
        internal readonly TaskCompletionSource Replaced = new();

        /// <summary>The result is there, and another deployment can begin.</summary>
        internal readonly TaskCompletionSource Finished = new();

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

        /// <summary>The deployment only cleans up and collects its messages. It no longer watches the service.</summary>
        internal bool IsFinishing;

        internal bool IsReady => ReadyAt is not null;
    }

    // For people. A later version can have other ones.
    private const string CheckingStep = "checking", StoppingStep = "stopping", StartingStep = "starting", WatchingStep = "watching", ConfirmingStep = "waiting for the PC", UndoingStep = "undoing";
}
