// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using XenoAtom.JsonRpc;
using XenoAtom.JsonRpc.Generated;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services.Testing;

/// <summary>
/// Runs a service or an app in a test, on any system. The test plays the clients and the other services, with the real calls, permissions and JSON. Only the sockets are replaced by memory.
/// </summary>
/// <remarks>
/// The service has its own thread, as on a machine. The objects that the test provides run on another one, one call at a time. What takes longer than 10 seconds fails, except in a debugger.
/// </remarks>
/// <example>
/// <code>
/// await using TestMachine machine = await TestMachine.StartAsync&lt;ClockService&gt;(provide: new FakeNetwork());
/// IClock clock = machine.Open&lt;IClock&gt;();
/// ClockState state = await clock.GetStateAsync();
/// </code>
/// </example>
public sealed class TestMachine : IAsyncDisposable
{
    private static readonly TimeSpan s_timeout = Debugger.IsAttached ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(10);

    private readonly MelodyServiceInfo _service;
    private readonly TestMachineOptions _options;
    private readonly Func<ServiceContext, object>? _create;
    private readonly Dictionary<string, string> _settings = [];
    private readonly Dictionary<string, SettingsSchema> _schemas = [];

    // The passwords in the settings, by their number. As on a machine, the service gets them only at its start.
    private readonly List<string> _secrets = [];
    private readonly TestOutput _output;
    private readonly TestDescriptors _descriptors = new();
    private readonly TestPlatform _platform;
    private readonly ServiceLoop _loop;
    private readonly Dictionary<string, Provided> _provided = [];
    private readonly string? _stateDirectory;
    private readonly bool _isStateDirectoryTemporary;

    // Any thread can use these, under the lock.
    private readonly Lock _gate = new();
    private readonly List<ContractConnection> _clients = [];
    private readonly List<TestApp> _apps = [];
    private readonly List<string> _removedPcs = [];
    private readonly HashSet<string> _conditions = [];
    private readonly List<Waiter> _waiters = [];
    private readonly Dictionary<string, OwnedFd> _kept = [];
    private TestProcess _process;
    private SettingsTrial? _change;
    private bool _isTrial;
    private bool _isDisposed;

    private TestMachine(MelodyServiceInfo service, TestMachineOptions options, Func<ServiceContext, object>? create)
    {
        _service = service;
        _options = options;
        _create = create;
        _isTrial = options.IsTrial;
        foreach (object provided in options.Provide) AddProvided(provided);
        AddSettings();
        _output = new TestOutput(options.Output);
        _platform = new TestPlatform(_descriptors, _output, time: null);
        _loop = _output.StartLoop("test machine");
        _loop.OnFailure = exception => _platform.Report("test machine", LogLevel.Error, "An exception that nobody has caught.", exception);
        foreach ((string name, OwnedFd descriptor) in options.Descriptors) _kept.Add(name, descriptor);
        _stateDirectory = options.StateDirectory;
        if (_stateDirectory is null && service.HasStateDirectory)
        {
            _stateDirectory = Directory.CreateTempSubdirectory("melody-test-").FullName;
            _isStateDirectoryTemporary = true;
        }
        _process = CreateProcess();
    }

    /// <summary>Gets what System calls in the process of the service that runs now.</summary>
    internal IMelodyProcess Process
    {
        get
        {
            lock (_gate) return _process.Contract;
        }
    }

    /// <summary>Gets the apps of <see cref="ConnectAppAsync()"/>.</summary>
    internal TestApp[] Apps
    {
        get
        {
            lock (_gate) return [.. _apps];
        }
    }

    /// <summary>Gets the keys of the PCs that have lost their access, as the service has told it.</summary>
    internal string[] RemovedPcs
    {
        get
        {
            lock (_gate) return [.. _removedPcs];
        }
    }

    /// <summary>An object of the test that implements a contract.</summary>
    private sealed record Provided(JsonRpcContractInfo Contract, object Service);

    private sealed record Waiter(string Condition, bool Value, TaskCompletionSource Changed);

    /// <summary>Starts a machine without a service, to test an app with <see cref="ConnectAppAsync()"/>.</summary>
    /// <param name="provide">The services that the app calls: objects that implement their contracts.</param>
    /// <returns>The machine. Dispose it at the end of the test.</returns>
    /// <exception cref="ArgumentException">An object implements no contract, or two implement the same one.</exception>
    public static Task<TestMachine> StartAsync(params object[] provide)
    {
        ArgumentNullException.ThrowIfNull(provide);
        MelodyServiceInfo<NoService>.Register(NoServiceInfo.Instance);
        return StartAsync<NoService>(new TestMachineOptions { Provide = provide });
    }

    /// <summary>Starts a service, and waits until it is ready.</summary>
    /// <typeparam name="T">The class with the <see cref="MelodyServiceAttribute"/>.</typeparam>
    /// <param name="provide">The other services that it calls: objects that implement their contracts.</param>
    /// <returns>The machine. Dispose it at the end of the test.</returns>
    /// <exception cref="ArgumentException">An object implements no contract, or two implement the same one.</exception>
    /// <exception cref="InvalidOperationException">The service cannot start. The inner exception is the one of the service.</exception>
    public static Task<TestMachine> StartAsync<T>(params object[] provide) where T : class
    {
        ArgumentNullException.ThrowIfNull(provide);
        return StartAsync<T>(new TestMachineOptions { Provide = provide });
    }

    /// <summary>Starts a service, and waits until it is ready.</summary>
    /// <typeparam name="T">The class with the <see cref="MelodyServiceAttribute"/>.</typeparam>
    /// <param name="options">What the service gets.</param>
    /// <returns>The machine. Dispose it at the end of the test.</returns>
    /// <exception cref="ArgumentException">An object implements no contract, or two implement the same one. Or the service does not have one of the settings, or a machine would refuse them.</exception>
    /// <exception cref="InvalidOperationException">The service cannot start. The inner exception is the one of the service.</exception>
    public static Task<TestMachine> StartAsync<T>(TestMachineOptions options) where T : class => StartAsync<T>(options, create: null);

    /// <summary>Starts a service that the test creates itself, and waits until it is ready. So the test can replace the part of the service that calls the kernel or the network.</summary>
    /// <typeparam name="T">The class with the <see cref="MelodyServiceAttribute"/>.</typeparam>
    /// <param name="options">What the service gets.</param>
    /// <param name="create">Creates the service, for each start of it. It runs on the thread of the service, and gets other services with <c>context.Melody.Open</c>. Without it, the machine creates the service as System does.</param>
    /// <returns>The machine. Dispose it at the end of the test.</returns>
    /// <exception cref="ArgumentException">An object implements no contract, or two implement the same one. Or the service does not have one of the settings, or a machine would refuse them.</exception>
    /// <exception cref="InvalidOperationException">The service cannot start. The inner exception is the one of the service.</exception>
    public static async Task<TestMachine> StartAsync<T>(TestMachineOptions options, Func<ServiceContext, T>? create) where T : class
    {
        ArgumentNullException.ThrowIfNull(options);
        var machine = new TestMachine(MelodyServiceInfo<T>.Info, options, create);
        try
        {
            await machine.StartProcessAsync(machine._process).ConfigureAwait(false);
            return machine;
        }
        catch
        {
            await machine.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Gets a client that has all permissions of the contract and of its objects. It also works after <see cref="RestartAsync"/>.</summary>
    /// <typeparam name="T">The interface with the <see cref="MelodyContractAttribute"/>.</typeparam>
    /// <returns>The client.</returns>
    /// <exception cref="ArgumentException">The service does not offer the contract.</exception>
    public T Open<T>() where T : class =>
        Open<T>(FindPermissions(JsonRpcContract<T>.Info));

    /// <summary>Gets a client that has only the given permissions.</summary>
    /// <typeparam name="T">The interface with the <see cref="MelodyContractAttribute"/>.</typeparam>
    /// <param name="permissions">The permissions with the name of their contract, for example <c>sample.clock/set</c>.</param>
    /// <returns>The client.</returns>
    /// <exception cref="ArgumentException">The service does not offer the contract.</exception>
    public T Open<T>(string[] permissions) where T : class => Open<T>(new ServiceCaller("test", 1000, permissions));

    /// <summary>Gets a client that the service sees as the given caller.</summary>
    /// <typeparam name="T">The interface with the <see cref="MelodyContractAttribute"/>.</typeparam>
    /// <param name="caller">What <see cref="ServiceCaller.Current"/> is in the methods of the service.</param>
    /// <returns>The client.</returns>
    /// <exception cref="ArgumentException">The service does not offer the contract.</exception>
    public T Open<T>(ServiceCaller caller) where T : class
    {
        ArgumentNullException.ThrowIfNull(caller);
        JsonRpcContractInfo<T> contract = JsonRpcContract<T>.Info;
        if (!_service.Provides.Contains(contract))
            throw new ArgumentException($"The service '{_service.Id}' does not offer {typeof(T).Name}, which is {contract.Name} {contract.Version}. It offers: {string.Join(", ", _service.Provides.Select(static provided => $"{provided.Name} {provided.Version}"))}.", nameof(T));

        var options = new JsonRpcOptions { IsTracingEnabled = false, OpenObject = end => _platform.OpenObject(_loop, end) };
        var connection = new ContractConnection(contract, (contract, other) => AcceptAsync(contract, caller, other), options, _platform, _loop, GetFailure);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            _clients.Add(connection);
        }
        return contract.CreateClient(connection);
    }

    /// <summary>
    /// Gets what <see cref="MelodyClient.ConnectAsync"/> gives to an app on a machine. The app can open the contracts of the service and those that the test provides, with all their permissions.
    /// </summary>
    /// <returns>The client. <see cref="StopAsync"/> cancels its <see cref="MelodyClient.Stopping"/>.</returns>
    public Task<MelodyClient> ConnectAppAsync()
    {
        string[] permissions = [.. _service.Provides.Concat(_provided.Values.Select(static provided => provided.Contract)).SelectMany(FindPermissions)];
        return ConnectAppAsync(new ServiceCaller("test.app", 1000, permissions));
    }

    /// <summary>Gets a client as <see cref="ConnectAppAsync()"/> does, for an app that the services see as the given caller.</summary>
    /// <param name="caller">What <see cref="ServiceCaller.Current"/> is in the methods of the services.</param>
    /// <returns>The client.</returns>
    public async Task<MelodyClient> ConnectAppAsync(ServiceCaller caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var app = new TestApp(new TestPlatform(_descriptors, _output, time: null), _descriptors, _output, _loop, new AppSystem(this, caller), caller.Component);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            _apps.Add(app);
        }
        return await app.StartAsync(caller.Component, [.. _provided.Keys, .. _service.Provides.Select(static contract => MelodyClient.GetWireName(contract))]).ConfigureAwait(false);
    }

    /// <summary>Gets whether the service has set a condition.</summary>
    /// <param name="name">The condition.</param>
    /// <returns>Its value. It is <see langword="false"/> before the service has set it, and again after <see cref="RestartAsync"/>.</returns>
    public bool GetCondition(string name)
    {
        VerifyCondition(name);
        lock (_gate) return _conditions.Contains(name);
    }

    /// <summary>Waits until the service sets a condition to <see langword="true"/>.</summary>
    /// <param name="name">The condition.</param>
    /// <returns>A task that ends when the condition is <see langword="true"/>.</returns>
    /// <exception cref="ArgumentException">The service has no <see cref="SetsConditionAttribute"/> with this name.</exception>
    /// <exception cref="InvalidOperationException">The service has ended.</exception>
    /// <exception cref="TimeoutException">It did not happen in 10 seconds.</exception>
    public Task WaitForConditionAsync(string name) => WaitForConditionAsync(name, true);

    /// <summary>Waits until a condition has a value.</summary>
    /// <param name="name">The condition.</param>
    /// <param name="value">The value.</param>
    /// <returns>A task that ends when the condition has the value.</returns>
    /// <exception cref="ArgumentException">The service has no <see cref="SetsConditionAttribute"/> with this name.</exception>
    /// <exception cref="InvalidOperationException">The service has ended.</exception>
    /// <exception cref="TimeoutException">It did not happen in 10 seconds.</exception>
    public async Task WaitForConditionAsync(string name, bool value)
    {
        VerifyCondition(name);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TestProcess process;
        lock (_gate)
        {
            if (_conditions.Contains(name) == value) return;
            process = _process;
            _waiters.Add(new Waiter(name, value, changed));
        }

        Task first = await Task.WhenAny(changed.Task, process.Ended, Task.Delay(s_timeout)).ConfigureAwait(false);
        if (first == changed.Task || changed.Task.IsCompleted) return;
        if (first == process.Ended) throw CreateEnded(process, $"so the condition '{name}' cannot become {Format(value)}");
        throw new TimeoutException($"The condition '{name}' did not become {Format(value)} in {s_timeout.TotalSeconds:0} seconds.");
    }

    /// <summary>Waits until the service fails, for example because of an exception in <see cref="ServiceContext.RunInBackground"/>.</summary>
    /// <returns>The exception that has ended the service.</returns>
    /// <exception cref="InvalidOperationException">The service was stopped.</exception>
    /// <exception cref="TimeoutException">It did not fail in 10 seconds.</exception>
    public async Task<Exception> WaitForFailureAsync()
    {
        TestProcess process;
        lock (_gate) process = _process;
        if (await Task.WhenAny(process.Ended, Task.Delay(s_timeout)).ConfigureAwait(false) != process.Ended)
            throw new TimeoutException($"The service did not fail in {s_timeout.TotalSeconds:0} seconds.");
        return await process.Ended.ConfigureAwait(false) ?? throw new InvalidOperationException("The service was stopped and has not failed.");
    }

    /// <summary>
    /// Ends the service as a crash does, in the middle of what it does and without <see cref="IServiceStop"/>, and starts it again. Its state directory and the descriptors of
    /// <see cref="ServiceContext.KeepAsync"/> stay. Its conditions become <see langword="false"/>. A change of <see cref="UseSettingsAsync"/> or <see cref="ServiceContext.ChangeSettingsAsync"/> that is not saved goes
    /// back.
    /// </summary>
    /// <returns>A task that ends when the new process is ready.</returns>
    /// <exception cref="InvalidOperationException">The service cannot start again.</exception>
    public Task RestartAsync() => RestartProcessAsync(null);

    private async Task RestartProcessAsync(TestProcess? failed)
    {
        TestProcess previous, next;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            if (failed is not null && failed != _process) return;
            // First, so that a call that the crash interrupts already waits for the new process.
            previous = _process;
            _process = next = CreateProcess();
            _change = null;
        }
        await previous.CrashAsync().ConfigureAwait(false);
        ResetConditions(next);
        await StartProcessAsync(next).ConfigureAwait(false);
    }

    /// <summary>
    /// Gives the service other values of a live group while it runs, as a machine does after a change, and waits until it uses them. They are on trial then, until <see cref="SaveSettingsAsync"/>. A second call before
    /// that ends the trial, as when nobody confirms the change on a machine: it can only bring the values from before back.
    /// </summary>
    /// <param name="settings">The record with all its values. Its passwords are those that the service has.</param>
    /// <returns>A task that ends when the service uses the values.</returns>
    /// <exception cref="ArgumentException">The service does not get this record while it runs, or a machine does not accept the values.</exception>
    /// <exception cref="InvalidOperationException">The service cannot use the values, and has got the ones from before again. Or it has ended, or its own change is not saved yet.</exception>
    public async Task UseSettingsAsync(object settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string type = settings.GetType().Name;
        MelodySettingsInfo group = _service.Settings.FirstOrDefault(group => group.Type == settings.GetType()) ?? throw new ArgumentException($"The service '{_service.Id}' does not get the settings {type}.", nameof(settings));
        SettingsSchema schema = _schemas[group.Name];
        if (!schema.IsLive) throw new ArgumentException($"The settings {type} are not live. A machine starts the service '{_service.Id}' again with other values.", nameof(settings));

        TestProcess process;
        SettingsTrial? change;
        string saved;
        lock (_gate) (process, change, saved) = (_process, _change, _settings[group.Name]);
        JsonObject before = JsonNode.Parse(await process.ConvertAsync(group, schema, saved).ConfigureAwait(false))!.AsObject();
        JsonObject values = JsonNode.Parse(await process.ConvertAsync(group, schema, Read(schema, group.WriteWithSecrets(settings), $"A machine does not accept the settings {type}")).ConfigureAwait(false))!.AsObject();
        if (!FindPasswords(before).SetEquals(FindPasswords(values))) throw new ArgumentException($"The settings {type} have another password than before. A machine starts the service '{_service.Id}' again then.", nameof(settings));
        string old = SettingsLayers.HideSecrets(schema, before).ToJsonString(), marked = SettingsLayers.HideSecrets(schema, values).ToJsonString();
        bool isBack = JsonNode.DeepEquals(JsonNode.Parse(group.AddDefaults(old)), JsonNode.Parse(group.AddDefaults(marked)));
        if (change is not null && !(isBack && change.IsUsed && change.Group == group.Name)) throw new InvalidOperationException($"The change before this one is not saved yet. A test saves it with {nameof(SaveSettingsAsync)}.");
        if (isBack && change is null) return; // A machine has nothing to tell then.
        try
        {
            SettingProblem[] problems = await process.Contract.CheckSettingsAsync(group.Name, marked, CancellationToken.None).ConfigureAwait(false);
            if (problems.Length > 0) throw new ArgumentException($"The service '{_service.Id}' does not accept the settings {type}: {string.Join(" ", problems.AsEnumerable())}", nameof(settings));
            // Saving must not acknowledge values while the service still decides whether it can use them.
            var trial = new SettingsTrial(group.Name, values.ToJsonString());
            lock (_gate)
            {
                if (process != _process || !ReferenceEquals(change, _change) || saved != _settings[group.Name]) throw new InvalidOperationException("The process or its settings changed during the check.");
                _change = trial;
            }
            string? problem = await TryUseAsync(process, group.Name, marked).ConfigureAwait(false);
            if (problem is null && !isBack)
            {
                lock (_gate)
                {
                    if (!ReferenceEquals(trial, _change)) throw new InvalidOperationException("The process has restarted during the change.");
                    _change = trial with { IsUsed = true };
                }
                return;
            }
            if (problem is not null && (isBack || await TryUseAsync(process, group.Name, old).ConfigureAwait(false) is not null))
            {
                await RestartProcessAsync(process).ConfigureAwait(false);
            }
            else
            {
                await KeepSettingsAsync(process).ConfigureAwait(false);
                lock (_gate) if (ReferenceEquals(trial, _change)) _change = null;
            }
            if (problem is not null) throw new InvalidOperationException($"The service '{_service.Id}' cannot use the settings {type}: {problem}");
        }
        catch (JsonRpcException) when (process.Ended.IsCompleted)
        {
            throw CreateEnded(process, "so it cannot use other settings");
        }

        HashSet<(string, string, string)> FindPasswords(JsonObject values) => [.. SettingsLayers.FindSecrets(schema, values).Where(static place => place.Number > 0)
            .Select(place => (place.Path, place.GetBinding(), _secrets[place.Number - 1]))];
    }

    private async Task<string?> TryUseAsync(TestProcess process, string group, string marked)
    {
        using var limit = new CancellationTokenSource(s_timeout, _options.Time ?? TimeProvider.System);
        try
        {
            string? problem = await process.Contract.UseSettingsAsync(group, marked, limit.Token).ConfigureAwait(false);
            if (!limit.IsCancellationRequested) return problem;
        }
        catch (Exception exception) when (limit.IsCancellationRequested && exception is OperationCanceledException or JsonRpcException)
        {
            // A late answer cannot keep the values.
        }
        return "The service did not use the settings in time.";
    }

    /// <summary>
    /// Saves the settings which the service tries, and tells it that: those of <see cref="TestMachineOptions.IsTrial"/>, <see cref="UseSettingsAsync"/> or <see cref="ServiceContext.ChangeSettingsAsync"/>. A machine
    /// saves a change by itself after 3 seconds or after the confirmation. Here, the test decides: until it calls this method, <see cref="RestartAsync"/> brings the old values back.
    /// </summary>
    /// <returns>A task that ends when the service knows it.</returns>
    /// <exception cref="InvalidOperationException">The service has ended, or it does not use the settings of its own change.</exception>
    public async Task SaveSettingsAsync()
    {
        TestProcess process;
        lock (_gate)
        {
            process = _process;
            if (_change is { } change)
            {
                if (!change.IsUsed) throw new InvalidOperationException($"The service '{_service.Id}' does not use the settings that it has asked for, so a machine would not save them.");
                _settings[change.Group] = change.Values;
                _change = null;
            }
        }
        try
        {
            await KeepSettingsAsync(process).ConfigureAwait(false);
        }
        catch (JsonRpcException) when (process.Ended.IsCompleted)
        {
            throw CreateEnded(process, "so its settings cannot be saved");
        }
    }

    private static async Task KeepSettingsAsync(TestProcess process)
    {
        await process.Contract.KeepSettingsAsync(CancellationToken.None).ConfigureAwait(false);

        // The first message has no answer. The process reads them in order.
        await process.Contract.PingAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Tells the apps to stop, and stops the service as a machine does.</summary>
    /// <returns>A task that ends when the service has stopped.</returns>
    /// <exception cref="InvalidOperationException">The service failed while it stopped.</exception>
    public async Task StopAsync()
    {
        TestProcess process;
        TestApp[] apps;
        lock (_gate) (process, apps) = (_process, [.. _apps]);
        foreach (TestApp app in apps) await app.StopAsync().ConfigureAwait(false);
        await process.StopAsync().ConfigureAwait(false);
    }

    /// <summary>Stops the service if it still runs, and deletes its state directory if the machine has created it.</summary>
    /// <returns>A task that ends when nothing of the machine runs anymore.</returns>
    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_isDisposed) return;
            _isDisposed = true;
        }

        try
        {
            await StopAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // It is in the output. An exception here would hide the one that has ended the test.
        }

        foreach (TestApp app in _apps) await app.EndAsync().ConfigureAwait(false);
        foreach (ContractConnection client in _clients) await client.CloseAsync().ConfigureAwait(false);
        await _platform.CrashAsync().ConfigureAwait(false);
        _loop.Stop();
        await _loop.Ended.ConfigureAwait(false);
        foreach (OwnedFd descriptor in _kept.Values) descriptor.Dispose();
        if (_isStateDirectoryTemporary) Directory.Delete(_stateDirectory!, recursive: true);
    }

    private static string Format(bool value) => value ? "true" : "false";

    /// <summary>Finds the permissions of a contract, also those for the methods of the objects that it returns.</summary>
    private static string[] FindPermissions(JsonRpcContractInfo contract)
    {
        // The generated class derives from JsonRpcContractInfo<T>.
        var names = new HashSet<string>();
        var types = new List<Type> { contract.GetType().BaseType!.GenericTypeArguments[0] };
        for (int i = 0; i < types.Count; i++)
        {
            foreach (MethodInfo method in types[i].GetMethods())
            {
                if (method.GetCustomAttribute<JsonRpcPermissionAttribute>() is { } permission) names.Add($"{contract.Name}/{permission.Name}");
                if (method.ReturnType is { IsGenericType: true, GenericTypeArguments: [var result] } && result.IsDefined(typeof(JsonRpcObjectAttribute), inherit: false) && !types.Contains(result)) types.Add(result);
            }
        }
        return [.. names];
    }

    private TestProcess CreateProcess() => new(_service, new TestPlatform(_descriptors, _output, _options.Time, _create), _descriptors, _output, _loop, new MachineSystem(this), ResetConditions);

    private Task StartProcessAsync(TestProcess process)
    {
        NamedDescriptor[] descriptors;
        bool isTrial;
        lock (_gate)
        {
            descriptors = [.. _kept.Select(static kept => new NamedDescriptor(kept.Key, kept.Value))];
            (isTrial, _isTrial) = (_isTrial, false);
        }
        return process.StartAsync(new StartInfo(_service.Id, _options.Version, _options.IsDevelopment, _stateDirectory, [.. _provided.Keys], descriptors) { Settings = _settings, IsTrial = isTrial, ImageTime = _options.ImageTime }, _schemas, number => _secrets[number - 1]);
    }

    /// <summary>Gives the service the connection of a client, as System does.</summary>
    private async Task AcceptAsync(JsonRpcContractInfo contract, ServiceCaller caller, OwnedFd connection)
    {
        TestProcess process;
        lock (_gate) process = _process;
        await process.Ready.ConfigureAwait(false);
        await process.Contract.AcceptAsync(contract.Name, contract.Version, caller, connection, CancellationToken.None).ConfigureAwait(false);
    }

    private JsonRpcException? GetFailure()
    {
        TestProcess process;
        lock (_gate) process = _process;
        if (!process.Ended.IsCompleted) return null;
        InvalidOperationException reason = CreateEnded(process, "so it cannot be called");
        return new JsonRpcException(JsonRpcErrorCodes.Unavailable, reason.Message, reason.InnerException);
    }

    private InvalidOperationException CreateEnded(TestProcess process, string consequence)
    {
        Exception? failure = process.Ended.Result;
        return new InvalidOperationException($"The service '{_service.Id}' has {(failure is null ? "stopped" : "failed")}, {consequence}{(failure is null ? "." : $": {failure.Message}")}", failure);
    }

    private void VerifyCondition(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!_service.Sets.Contains(name))
            throw new ArgumentException($"The service '{_service.Id}' does not set the condition '{name}'. {(_service.Sets.Count == 0 ? "It sets none." : $"It sets: {string.Join(", ", _service.Sets)}.")}", nameof(name));
    }

    private void SetCondition(string name, bool value)
    {
        lock (_gate)
        {
            if (value ? !_conditions.Add(name) : !_conditions.Remove(name)) return;
            _waiters.RemoveAll(waiter => waiter.Condition == name && waiter.Value == value && waiter.Changed.TrySetResult());
        }
    }

    /// <summary>Makes all conditions <see langword="false"/> when a process ends or replaces another one, unless a newer one has replaced it: then they belong to that one.</summary>
    private void ResetConditions(TestProcess process)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_process, process)) return;
            foreach (string name in _service.Sets) SetCondition(name, false);
        }
    }

    private void Keep(string name, OwnedFd descriptor)
    {
        lock (_gate)
        {
            if (_kept.Remove(name, out OwnedFd? previous)) previous.Dispose();
            _kept.Add(name, descriptor);
        }
    }

    /// <summary>Connects a client with an object of the test.</summary>
    private async Task ServeAsync(string contract, int version, ServiceCaller caller, OwnedFd connection)
    {
        if (_service.Provides.FirstOrDefault(own => own.Name == contract && own.Version == version) is { } own)
        {
            // Its own contract, which only a service with all contracts can open.
            await AcceptAsync(own, new ServiceCaller(_service.Id, 900, FindPermissions(own)), connection).ConfigureAwait(false);
            return;
        }

        var options = new JsonRpcOptions
        {
            Context = _loop,
            State = caller,
            IsTracingEnabled = false,
            OnFailure = failure => _platform.Report("test machine", LogLevel.Error, $"{failure.Method} of the test failed.", failure.Exception),
            CreateObjectPair = () => _platform.CreateObjectPair(new LoopShare(_loop)),
        };
        Provided? provided = _provided.GetValueOrDefault(MelodyClient.GetWireName(contract, version));
        var client = new JsonRpcConnection(_platform.CreateTransport(_loop, connection, provided is null ? 0 : ServicePlatform.GetMaxAttachments(provided.Contract)), options);
        if (provided is not null)
        {
            client.Serve(provided.Contract, provided.Service);
            client.Start();
        }
        else
        {
            await client.CloseAsync(new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The test provides no {contract} {version}.")).ConfigureAwait(false);
        }
    }

    /// <summary>Checks the groups of settings as System does, and whether the program and the schema of each group say the same.</summary>
    private void AddSettings()
    {
        if (_options.Settings.Any(static settings => settings is null)) throw new ArgumentException("A group of settings cannot be null.", "options");
        foreach (MelodySettingsInfo group in _service.Settings)
        {
            SettingsSchema schema = ReadSchema(group);
            VerifyDefaults(group, schema);
            object[] given = [.. _options.Settings.Where(settings => settings.GetType() == group.Type)];
            if (given.Length > 1) throw new ArgumentException($"The settings {group.Type.Name} are there twice.", "options");
            _settings.Add(group.Name, given.Length == 0 ? "{}" : Read(schema, group.WriteWithSecrets(given[0]), $"A machine does not accept the settings {group.Type.Name}"));
            _schemas.Add(group.Name, schema);
        }
        VerifySize(_service.Id, _settings);
        if (_options.Settings.FirstOrDefault(settings => !_service.Settings.Any(group => group.Type == settings.GetType())) is { } unknown)
            throw new ArgumentException($"The service '{_service.Id}' does not get the settings {unknown.GetType().Name}. {(_service.Settings.Count == 0 ? "It has none." : $"It has: {string.Join(", ", _service.Settings.Select(static group => group.Type.Name))}.")}", "options");
    }

    /// <summary>Checks that all groups of settings fit into one message.</summary>
    /// <exception cref="ArgumentException">They do not.</exception>
    internal static void VerifySize(string service, Dictionary<string, string> settings)
    {
        if (SettingsChecker.GetMessageSize(settings.Select(static group => (group.Key, group.Value))) > SettingsChecker.MaxBytes)
            throw new ArgumentException($"The settings of '{service}' do not fit into the {SettingsChecker.MaxBytes} bytes that a service can get at its start.", "options");
    }

    /// <summary>Finds the schema that the build has written for a group. On a machine, it is in <c>service.json</c>.</summary>
    private static SettingsSchema ReadSchema(MelodySettingsInfo group)
    {
        JsonRpcGeneratedFileAttribute file = group.Type.Assembly.GetCustomAttributes<JsonRpcGeneratedFileAttribute>().FirstOrDefault(file => file.Path == $"{group.Name}.schema.json")
            ?? throw new InvalidOperationException($"The settings {group.Type.Name} have no schema. Their project needs the SDK XenoAtom.Melody.Sdk, which generates it.");
        try
        {
            using JsonDocument document = JsonDocument.Parse(file.Content);
            return SettingsSchema.Parse(document.RootElement);
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidOperationException($"A machine cannot read the schema of the settings {group.Type.Name}: {exception.Message}.", exception);
        }
    }

    /// <summary>Checks that the service gets the defaults that the schema has. A person sees those of the schema.</summary>
    private static void VerifyDefaults(MelodySettingsInfo group, SettingsSchema schema)
    {
        JsonObject record = JsonNode.Parse(group.AddDefaults("{}"))!.AsObject();
        foreach (SettingMember member in schema.Root.Members)
        {
            if (!JsonNode.DeepEquals(record[member.Name], JsonNode.Parse(member.Default!.Value.GetRawText())))
                throw new InvalidOperationException($"Without a value for '{member.Name}', the record {group.Type.Name} has {record[member.Name]?.ToJsonString() ?? "null"}, and its schema says {member.Default.Value.GetRawText()}.");
        }
    }

    /// <summary>Reads values as System does.</summary>
    /// <returns>The values in their usual spelling.</returns>
    /// <exception cref="ArgumentException">Something is wrong with them.</exception>
    private string Read(SettingsSchema schema, string values, string message)
    {
        var problems = new List<SettingProblem>();
        JsonObject given = JsonNode.Parse(values)!.AsObject();
        foreach (SecretPlace place in SettingsLayers.FindSecrets(schema, given))
        {
            if (place.Value is not JsonValue secret)
            {
                // A setting itself is always there, but System leaves an entry out.
                if (place.IsInEntry) problems.Add(new SettingProblem(place.Path, "The password is lost. An entry with it does not reach the service."));
                continue;
            }
            string text = secret.GetValue<string>();
            if (SettingsChecker.FindSecretProblem(place.Member.Type, text) is { } problem) problems.Add(new SettingProblem(place.Path, problem));
            _secrets.Add(text);
            place.Value = SecretReference.Create(_secrets.Count);
        }
        JsonObject result = SettingsChecker.Read(schema, SettingsLayers.ToElement(given), isLayer: false, problems);
        if (problems.Count > 0) throw new ArgumentException($"{message}: {string.Join(" ", problems)}", "options");

        // A record has all settings. An old one, or one that replaces it, is there for a machine only when somebody has set it.
        foreach (SettingMember member in schema.Root.Members.Where(member => member.ReplacedBy is not null || SettingsLayers.GetOld(schema, member.Name).Any()))
        {
            if (JsonNode.DeepEquals(result[member.Name], JsonNode.Parse(member.Default!.Value.GetRawText()))) result.Remove(member.Name);
        }
        SettingsLayers.RemoveIgnored(schema, result, result.ContainsKey);
        return result.ToJsonString();
    }

    private void AddProvided(object service)
    {
        ArgumentNullException.ThrowIfNull(service);
        bool isUsed = false;
        foreach (Type type in service.GetType().GetInterfaces())
        {
            if (!type.IsDefined(typeof(JsonRpcContractAttribute), inherit: false)) continue;
            PropertyInfo info = typeof(JsonRpcContract<>).MakeGenericType(type).GetProperty(nameof(JsonRpcContract<object>.Info))!;
            var contract = (JsonRpcContractInfo)info.GetValue(null, BindingFlags.DoNotWrapExceptions, null, null, null)!;
            if (!_provided.TryAdd(MelodyClient.GetWireName(contract), new Provided(contract, service))) throw new ArgumentException($"Two objects implement {type.Name}.", "provide");
            isUsed = true;
        }
        if (!isUsed) throw new ArgumentException($"{service.GetType().Name} implements no interface with a [MelodyContract].", "provide");
    }

    /// <summary>Checks a change that the service makes in its own settings, as System does.</summary>
    /// <exception cref="JsonRpcException">The service does not have the group, or the change before this one is not saved.</exception>
    private async Task<ServiceSettingsAnswer> ChangeSettingsAsync(ServiceSettingsRequest request)
    {
        TestProcess process;
        string saved;
        lock (_gate)
        {
            if (!_schemas.ContainsKey(request.Group)) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"{_service.Id} has no settings '{request.Group}'. A service can change only its own ones.");
            if (_change is not null) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The change before this one is not saved yet. A test saves it with {nameof(SaveSettingsAsync)}.");
            process = _process;
            saved = _settings[request.Group];
        }

        SettingsSchema schema = _schemas[request.Group];
        MelodySettingsInfo group = _service.Settings.First(settings => settings.Name == request.Group);
        JsonObject before = JsonNode.Parse(await process.ConvertAsync(group, schema, saved).ConfigureAwait(true))!.AsObject();
        List<SettingProblem> problems = SettingsLayers.CheckSecretNumbers(request.Edits);
        if (problems.Count > 0) return new ServiceSettingsAnswer([.. problems]);
        JsonObject? values = SettingsLayers.Apply(schema, before, [], request.Edits, problems);
        bool canRestore = false;
        if (values is not null)
        {
            SettingsLayers.RestoreSecrets(schema, values, before, "There is no password here that could stay, and a service cannot set one.", problems);

            // An entry that is removed is still there as null.
            values = SettingsLayers.Merge(schema, new SettingsLayer(SettingsLayers.Machine, values));
            List<SecretPlace> known = SettingsLayers.FindSecrets(schema, before), next = SettingsLayers.FindSecrets(schema, values);
            // After a password removal only a new start can bring its text back.
            canRestore = schema.IsLive && known.All(place => place.Number == 0 || next.Exists(other => other.Path == place.Path && other.Number == place.Number));
            problems.AddRange(next.Where(place => place.Number > 0 && known.Find(other => other.Path == place.Path)?.GetBinding() != place.GetBinding())
                .Select(static place => new SettingProblem(place.Path, place.DescribeOtherBinding())));
        }
        if (values is null || problems.Count > 0) return new ServiceSettingsAnswer([.. problems]);
        if (JsonNode.DeepEquals(before, values)) return new ServiceSettingsAnswer([]);

        string marked = SettingsLayers.HideSecrets(schema, values).ToJsonString();
        SettingProblem[] refused = await process.Contract.CheckSettingsAsync(request.Group, marked, CancellationToken.None).ConfigureAwait(true);
        if (refused.Length > 0) return new ServiceSettingsAnswer(refused);
        string? restore = canRestore ? SettingsLayers.HideSecrets(schema, before).ToJsonString() : null;
        lock (_gate)
        {
            if (_process != process || _change is not null || saved != _settings[request.Group]) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The process or its settings changed during the check.");
            _change = new SettingsTrial(request.Group, values.ToJsonString(), Restore: restore);
        }
        return new ServiceSettingsAnswer([], marked);
    }

    private async Task AnswerOwnChangeAsync(string? problem)
    {
        TestProcess process;
        SettingsTrial trial;
        lock (_gate)
        {
            if (_change is not { IsUsed: false } change) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The machine does not wait for the service to use other settings.");
            if (problem is null)
            {
                _change = change with { IsUsed = true };
                return;
            }
            (process, trial) = (_process, change);
        }

        // If a restart is necessary the test calls RestartAsync after it has seen the exception in the service.
        if (trial.Restore is null || await TryUseAsync(process, trial.Group, trial.Restore).ConfigureAwait(false) is not null) return;
        await KeepSettingsAsync(process).ConfigureAwait(false);
        lock (_gate) if (ReferenceEquals(trial, _change)) _change = null;
    }

    /// <summary>A change while the service runs that is not saved.</summary>
    private sealed record SettingsTrial(string Group, string Values, bool IsUsed = false, string? Restore = null);

    /// <summary>What System does for the service. It runs on the loop of the machine.</summary>
    private sealed class MachineSystem(TestMachine machine) : IMelodySystem
    {
        public Task OpenAsync(string contract, int version, OwnedFd connection, CancellationToken cancellationToken) =>
            machine.ServeAsync(contract, version, new ServiceCaller(machine._service.Id, 900, []), connection);

        public Task OpenForPcAsync(string contract, int version, RelayedPc pc, OwnedFd connection, CancellationToken cancellationToken) =>
            machine.ServeAsync(contract, version, new ServiceCaller(machine._service.Id, 900, []) { Pc = pc }, connection);

        public Task RemovePcAsync(string key, CancellationToken cancellationToken)
        {
            lock (machine._gate) machine._removedPcs.Add(key);
            return Task.CompletedTask;
        }

        public Task SetConditionAsync(string name, bool value, CancellationToken cancellationToken)
        {
            machine.SetCondition(name, value);
            return Task.CompletedTask;
        }

        public Task KeepAsync(string name, OwnedFd descriptor, CancellationToken cancellationToken)
        {
            machine.Keep(name, descriptor);
            return Task.CompletedTask;
        }

        public Task<ServiceSettingsAnswer> ChangeSettingsAsync(ServiceSettingsRequest request, CancellationToken cancellationToken) => machine.ChangeSettingsAsync(request);

        public Task UseSettingsAsync(string? problem, CancellationToken cancellationToken) => machine.AnswerOwnChangeAsync(problem);
    }

    /// <summary>What System does for an app. It runs on the loop of the machine.</summary>
    private sealed class AppSystem(TestMachine machine, ServiceCaller caller) : IMelodySystem
    {
        public async Task OpenAsync(string contract, int version, OwnedFd connection, CancellationToken cancellationToken)
        {
            if (machine._service.Provides.FirstOrDefault(provided => provided.Name == contract && provided.Version == version) is not { } own)
            {
                await machine.ServeAsync(contract, version, caller, connection);
            }
            else if (machine.GetFailure() is { } failure)
            {
                await new JsonRpcConnection(machine._platform.CreateTransport(machine._loop, connection, maxAttachments: 0)).CloseAsync(failure);
            }
            else
            {
                using (connection) await machine.AcceptAsync(own, caller, connection);
            }
        }

        public Task OpenForPcAsync(string contract, int version, RelayedPc pc, OwnedFd connection, CancellationToken cancellationToken) => OpenAsync(contract, version, connection, cancellationToken);

        public Task RemovePcAsync(string key, CancellationToken cancellationToken) => throw new JsonRpcException(JsonRpcErrorCodes.Denied, "An app has no paired PCs.");

        public Task SetConditionAsync(string name, bool value, CancellationToken cancellationToken) => throw new JsonRpcException(JsonRpcErrorCodes.Denied, "An app sets no condition.");

        public Task KeepAsync(string name, OwnedFd descriptor, CancellationToken cancellationToken)
        {
            descriptor.Dispose();
            throw new JsonRpcException(JsonRpcErrorCodes.Denied, "An app keeps nothing.");
        }

        public Task<ServiceSettingsAnswer> ChangeSettingsAsync(ServiceSettingsRequest request, CancellationToken cancellationToken) => throw new JsonRpcException(JsonRpcErrorCodes.Denied, "An app has no settings.");

        public Task UseSettingsAsync(string? problem, CancellationToken cancellationToken) => throw new JsonRpcException(JsonRpcErrorCodes.Denied, "An app has no settings.");
    }

    /// <summary>The service of a machine that only has an app.</summary>
    private sealed class NoService;

    private sealed class NoServiceInfo : MelodyServiceInfo<NoService>
    {
        internal static NoServiceInfo Instance { get; } = new();

        public override string Id => "test.machine";

        public override IReadOnlyList<JsonRpcContractInfo> Provides => [];

        public override NoService Create(ServiceContext context) => new();

        public override bool Serve(JsonRpcConnection connection, NoService service, string contract, int version) => false;
    }
}
