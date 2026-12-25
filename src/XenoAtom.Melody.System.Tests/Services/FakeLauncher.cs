// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Starts processes that exist only in the test, and checks that the manager follows the rules of <see cref="IServiceLauncher"/>.</summary>
internal sealed class FakeLauncher(Func<ServiceLoop> loop, ManualTime time) : IServiceLauncher
{
    /// <summary>Gets all processes, the oldest first.</summary>
    internal List<FakeProcess> Processes { get; } = [];

    /// <summary>Gets what has happened to the processes, in this order, such as <c>stop a</c>.</summary>
    internal List<string> Journal { get; } = [];

    /// <summary>Gets or sets what each process gets, before <see cref="Prepare"/>.</summary>
    internal Action<FakeProcess>? Created { get; set; }

    /// <summary>Gets or sets what changes a process before it starts. It can also throw.</summary>
    internal Action<FakeProcess>? Prepare { get; set; }

    /// <summary>Gets what must not happen. The manager catches the exceptions of a launcher and of handlers, so an assertion there would be lost.</summary>
    internal List<string> Problems { get; } = [];

    internal ServiceLoop Loop => loop();

    internal ManualTime Time => time;

    /// <summary>Gets or sets what prepares a process before it is launched, or <see langword="null"/> when there is nothing to do. Only then does the journal have <c>prepare a</c>.</summary>
    internal Func<ServiceEntry, Task>? OnPrepare { get; set; }

    public Task PrepareAsync(ServiceEntry service)
    {
        Check(Loop.IsCurrent, "PrepareAsync is not on the loop.");
        Check(Processes.Where(process => process.Id == service.Id).All(static process => process.DisposeCount == 1), $"A preparation while a process of {service.Id} exists.");
        if (OnPrepare is null) return Task.CompletedTask;
        Journal.Add($"prepare {service.Id}");
        return OnPrepare(service);
    }

    public IServiceProcess Launch(ServiceEntry service, int attempt, DevelopmentLaunch? development)
    {
        Check(Loop.IsCurrent, "Launch is not on the loop.");
        Check(Processes.Where(process => process.Id == service.Id).All(static process => process.DisposeCount == 1), $"A second process of {service.Id}.");
        var process = new FakeProcess(this, service.Id, attempt, 100 + Processes.Count) { Path = service.Path, Settings = development, Development = development is null ? null : new FakeDevelopmentAccess(development.HotReload is not null) };
        Created?.Invoke(process);
        Prepare?.Invoke(process);
        Processes.Add(process);
        Journal.Add($"launch {service.Id}");
        return process;
    }

    internal void Check(bool condition, string problem)
    {
        if (!condition) Problems.Add(problem);
    }

    internal FakeProcess Last(string id) => Processes.Last(process => process.Id == id);

    internal int Count(string id) => Processes.Count(process => process.Id == id);
}

/// <summary>A process of a service that does what it should, unless the test changes one of its answers.</summary>
internal sealed class FakeProcess(FakeLauncher launcher, string id, int attempt, int processId) : IServiceProcess, IMelodyProcess
{
    // Completed on the loop, and without RunContinuationsAsynchronously: that one can take the way over the thread pool, and a test would not know when the manager has seen it.
    private readonly TaskCompletionSource<ServiceExit> _ended = new();
    private readonly TaskCompletionSource<string?> _disconnected = new();
    private readonly List<TimeSpan> _pings = [];

    internal string Id => id;

    /// <summary>Gets the folder of the service, which tells the version.</summary>
    internal required string Path { get; init; }

    internal int Attempt => attempt;

    /// <summary>Gets what development opens in the sandbox, or <see langword="null"/> for a normal start.</summary>
    internal required DevelopmentLaunch? Settings { get; init; }

    /// <summary>Gets the way into the sandbox, which only a start for development has.</summary>
    internal required FakeDevelopmentAccess? Development { get; init; }

    /// <summary>Gets or sets the answer to the start. The default is an answer at once.</summary>
    internal Func<Task> OnStart { get; set; } = static () => Task.CompletedTask;

    /// <summary>Gets or sets the answer to the check of a group of settings. By default, nothing is wrong.</summary>
    internal Func<string, string, Task<SettingProblem[]>> OnCheckSettings { get; set; } = static (_, _) => Task.FromResult<SettingProblem[]>([]);

    /// <summary>Gets or sets the answer to the conversion of old settings. By default, the service has none.</summary>
    internal Func<string, string, Task<string>> OnReplaceSettings { get; set; } = static (group, _) => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The settings '{group}' have none that is replaced.");

    /// <summary>Gets or sets the answer to other values of a live group. By default, the service uses them at once.</summary>
    internal Func<string, CancellationToken, Task<string?>> OnUseSettings { get; set; } = static (_, _) => Task.FromResult<string?>(null);

    /// <summary>Gets the values of live groups that the service has got since its start, the oldest first.</summary>
    internal List<string> LiveSettings { get; } = [];

    internal Func<Task> OnPing { get; set; } = static () => Task.CompletedTask;

    /// <summary>Gets or sets the answer to the stop. The default is an answer and the end of the process.</summary>
    internal Func<FakeProcess, CancellationToken, Task> OnStop { get; set; } = static (process, _) =>
    {
        process.End(exitCode: 0);
        return Task.CompletedTask;
    };

    internal bool IsAbortIgnored { get; set; }

    internal bool IsKillIgnored { get; set; }

    internal IReadOnlyList<TimeSpan> Pings => _pings;

    internal int DisposeCount { get; private set; }

    internal int KillsAfterEnd { get; private set; }

    /// <summary>Gets or sets what happens with a new connection. The descriptor belongs to System.</summary>
    internal Func<string, int, ServiceCaller, OwnedFd, Task> OnAccept { get; set; } = static (_, _, _, _) => throw new NotSupportedException();

    internal bool HasEnded { get; private set; }

    public int ProcessId => processId;

    public StartInfo StartInfo { get; } = new(id, "1.0.0", false, null, [], []);

    /// <summary>Gets the settings that the service has got at its start, or <see langword="null"/> before that.</summary>
    internal Dictionary<string, string>? StartSettings { get; private set; }

    /// <summary>Gets whether these settings were only tried.</summary>
    internal bool IsTrial { get; private set; }

    /// <summary>The service has got other settings while it runs, and tries them.</summary>
    internal void TrySettings() => (IsTrial, HasSavedSettings) = (true, false);

    /// <summary>Gets whether the process knows that its settings are saved.</summary>
    internal bool HasSavedSettings { get; private set; }

    public IMelodyProcess Control => this;

    IDevelopmentAccess? IServiceProcess.Development => Development;

    public Task<string?> Disconnected => _disconnected.Task;

    public Task<ServiceExit> Ended => _ended.Task;

    /// <summary>Ends the process, and its connection too. The manager sees it with a later callback of the loop. From any thread.</summary>
    internal void End(int? exitCode = null, int? signal = null)
    {
        EndWithoutDisconnect(exitCode, signal);
        Disconnect(null);
    }

    /// <summary>Ends the process, but the end of the connection is not seen.</summary>
    internal void EndWithoutDisconnect(int? exitCode = null, int? signal = null)
    {
        HasEnded = true;
        launcher.Loop.Post(_ =>
        {
            Development?.End();
            _ended.TrySetResult(new ServiceExit(exitCode, signal));
        }, null);
    }

    internal void Disconnect(string? reason) => launcher.Loop.Post(_ => _disconnected.TrySetResult(reason), null);

    /// <summary>An answer that never comes, also when the connection has ended.</summary>
    internal static Task Never() => new TaskCompletionSource().Task;

    /// <summary>An error of the service.</summary>
    internal static Task Fail(string message, int code = ServiceErrorCodes.StartFailed) => Task.FromException(new JsonRpcException(code, message));

    public void Abort()
    {
        Write("abort");
        if (!IsAbortIgnored) End(signal: 6);
    }

    public void Kill()
    {
        if (HasEnded)
        {
            KillsAfterEnd++;
            return;
        }
        Write("kill");
        if (!IsKillIgnored) End(signal: 9);
    }

    public void Dispose()
    {
        launcher.Check(launcher.Loop.IsCurrent, "Dispose is not on the loop.");
        launcher.Check(HasEnded, $"{id} is disposed before its end.");
        launcher.Check(KillsAfterEnd > 0, $"The rest of the group of {id} is not killed.");
        DisposeCount++;
    }

    public Task StartAsync(StartInfo info, CancellationToken cancellationToken)
    {
        launcher.Check(info with { Settings = StartInfo.Settings, IsTrial = false } == StartInfo, "Another StartInfo.");
        Verify();
        StartSettings = info.Settings;
        IsTrial = info.IsTrial;
        return OnStart();
    }

    public Task PingAsync(CancellationToken cancellationToken)
    {
        Verify();
        _pings.Add(launcher.Time.SinceBoot);
        return OnPing();
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Verify();
        Write("stop");
        return OnStop(this, cancellationToken);
    }

    public Task AcceptAsync(string contract, int version, ServiceCaller caller, OwnedFd connection, CancellationToken cancellationToken)
    {
        Verify();
        return OnAccept(contract, version, caller, connection);
    }

    public Task<SettingProblem[]> CheckSettingsAsync(string group, string values, CancellationToken cancellationToken)
    {
        Verify();
        return OnCheckSettings(group, values);
    }

    public Task<string> ReplaceSettingsAsync(string group, string values, CancellationToken cancellationToken)
    {
        Verify();
        return OnReplaceSettings(group, values);
    }

    public Task<string?> UseSettingsAsync(string group, string values, CancellationToken cancellationToken)
    {
        Verify();
        LiveSettings.Add(values);
        TrySettings();
        return OnUseSettings(values, cancellationToken);
    }

    public Task KeepSettingsAsync(CancellationToken cancellationToken)
    {
        Verify();
        launcher.Check(IsTrial && !HasSavedSettings, $"{id} does not try any settings.");
        HasSavedSettings = true;
        return Task.CompletedTask;
    }

    public Task SetLogLevelAsync(string logger, string level, CancellationToken cancellationToken) => throw new NotSupportedException();

    private void Write(string what) => launcher.Journal.Add($"{what} {id}");

    private void Verify()
    {
        launcher.Check(launcher.Loop.IsCurrent, "A call is not on the loop.");
        launcher.Check(DisposeCount == 0, $"{id} is called after it was disposed.");
    }
}

/// <summary>The openings of a process that exists only in the test. Its descriptors are numbers.</summary>
internal sealed class FakeDevelopmentAccess(bool hasHotReload) : IDevelopmentAccess
{
    private readonly TaskCompletionSource _ended = new();
    private readonly TaskCompletionSource<int> _agent = new();

    public bool HasHotReload => hasHotReload;

    /// <summary>Gets or sets the answer to a connection for diagnostics.</summary>
    internal Func<OwnedFd> OnConnectDiagnostics { get; set; } = static () => CreateDescriptor(1);

    internal static OwnedFd CreateDescriptor(int number) => OwnedFd.CreateForTesting(number, static _ => 0);

    /// <summary>The agent of Hot Reload connects. On the loop.</summary>
    internal void Connect(int number) => _agent.SetResult(number);

    internal void End() => _ended.TrySetResult();

    public async Task<OwnedFd?> AcceptHotReloadAsync(CancellationToken cancellationToken)
    {
        await Task.WhenAny(_agent.Task, _ended.Task).WaitAsync(cancellationToken);
        if (_ended.Task.IsCompleted) return null;
        End(); // A process has one agent.
        return CreateDescriptor(await _agent.Task);
    }

    public OwnedFd ConnectDiagnostics() => OnConnectDiagnostics();
}
