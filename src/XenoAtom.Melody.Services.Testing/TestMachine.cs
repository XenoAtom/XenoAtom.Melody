// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Reflection;
using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Services.Control;
using XenoAtom.Melody.Services.Generated;

namespace XenoAtom.Melody.Services.Testing;

/// <summary>
/// Runs a service in a test, on any system. The test plays the clients and the other services, with the real calls, permissions and JSON. Only the sockets are replaced by memory.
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
    private readonly HashSet<string> _conditions = [];
    private readonly List<Waiter> _waiters = [];
    private readonly Dictionary<string, OwnedFd> _kept = [];
    private TestProcess _process;
    private bool _isDisposed;

    private TestMachine(MelodyServiceInfo service, TestMachineOptions options, Func<ServiceContext, object>? create)
    {
        _service = service;
        _options = options;
        _create = create;
        foreach (object provided in options.Provide) AddProvided(provided);
        AddSettings();
        _output = new TestOutput(options.Output);
        _platform = new TestPlatform(_descriptors, _output, time: null);
        _loop = ServiceLoop.Start("test machine");
        _loop.OnFailure = exception => _platform.Report("test machine", LogLevel.Error, "An exception that nobody has caught.", exception);
        _output.Follow(_loop);
        foreach ((string name, OwnedFd descriptor) in options.Descriptors) _kept.Add(name, descriptor);
        _stateDirectory = options.StateDirectory;
        if (_stateDirectory is null && service.HasStateDirectory)
        {
            _stateDirectory = Directory.CreateTempSubdirectory("melody-test-").FullName;
            _isStateDirectoryTemporary = true;
        }
        _process = CreateProcess();
    }

    /// <summary>An object of the test that implements a contract.</summary>
    private sealed record Provided(JsonRpcContractInfo Contract, object Service);

    private sealed record Waiter(string Condition, bool Value, TaskCompletionSource Changed);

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
    /// <exception cref="ArgumentException">An object implements no contract, or two implement the same one. Or the service does not have one of the settings.</exception>
    /// <exception cref="InvalidOperationException">The service cannot start. The inner exception is the one of the service.</exception>
    public static Task<TestMachine> StartAsync<T>(TestMachineOptions options) where T : class => StartAsync<T>(options, create: null);

    /// <summary>Starts a service that the test creates itself, and waits until it is ready. So the test can replace the part of the service that calls the kernel or the network.</summary>
    /// <typeparam name="T">The class with the <see cref="MelodyServiceAttribute"/>.</typeparam>
    /// <param name="options">What the service gets.</param>
    /// <param name="create">Creates the service, for each start of it. It runs on the thread of the service, and gets other services with <c>context.Melody.Open</c>. Without it, the machine creates the service as System does.</param>
    /// <returns>The machine. Dispose it at the end of the test.</returns>
    /// <exception cref="ArgumentException">An object implements no contract, or two implement the same one. Or the service does not have one of the settings.</exception>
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

    /// <summary>Gets a client that has all permissions of the contract. It also works after <see cref="RestartAsync"/>.</summary>
    /// <typeparam name="T">The interface with the <see cref="MelodyContractAttribute"/>.</typeparam>
    /// <returns>The client.</returns>
    /// <exception cref="ArgumentException">The service does not offer the contract.</exception>
    public T Open<T>() where T : class => Open<T>(GetPermissions(JsonRpcContract<T>.Info));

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
            throw new ArgumentException($"The service '{_service.Id}' does not offer {typeof(T).Name}. It offers: {string.Join(", ", _service.Provides.Select(static provided => provided.Name))}.", nameof(T));

        var connection = new ContractConnection(contract, (contract, other) => AcceptAsync(contract, caller, other), new JsonRpcOptions { IsTracingEnabled = false }, _platform, _loop, GetFailure);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            _clients.Add(connection);
        }
        return contract.CreateClient(connection);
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
    /// <see cref="ServiceContext.KeepAsync"/> stay. Its conditions become <see langword="false"/>.
    /// </summary>
    /// <returns>A task that ends when the new process is ready.</returns>
    /// <exception cref="InvalidOperationException">The service cannot start again.</exception>
    public async Task RestartAsync()
    {
        TestProcess previous, next;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            // First, so that a call that the crash interrupts already waits for the new process.
            previous = _process;
            _process = next = CreateProcess();
        }
        await previous.CrashAsync().ConfigureAwait(false);
        ResetConditions(next);
        await StartProcessAsync(next).ConfigureAwait(false);
    }

    /// <summary>Stops the service as a machine does.</summary>
    /// <returns>A task that ends when the service has stopped.</returns>
    /// <exception cref="InvalidOperationException">The service failed while it stopped.</exception>
    public async Task StopAsync()
    {
        TestProcess process;
        lock (_gate) process = _process;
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

        foreach (ContractConnection client in _clients) await client.CloseAsync().ConfigureAwait(false);
        await _platform.CrashAsync().ConfigureAwait(false);
        _loop.Stop();
        await _loop.Ended.ConfigureAwait(false);
        foreach (OwnedFd descriptor in _kept.Values) descriptor.Dispose();
        if (_isStateDirectoryTemporary) Directory.Delete(_stateDirectory!, recursive: true);
    }

    private static string Format(bool value) => value ? "true" : "false";

    private static string[] GetPermissions(JsonRpcContractInfo contract) => [.. contract.Methods.Select(static method => method.Permission).OfType<string>().Distinct()];

    private TestProcess CreateProcess() => new(_service, new TestPlatform(_descriptors, _output, _options.Time, _create), _descriptors, _output, _loop, new MachineSystem(this), ResetConditions);

    private Task StartProcessAsync(TestProcess process)
    {
        NamedDescriptor[] descriptors;
        lock (_gate) descriptors = [.. _kept.Select(static kept => new NamedDescriptor(kept.Key, kept.Value))];
        return process.StartAsync(new StartInfo(_service.Id, _options.Version, _options.IsDevelopment, _stateDirectory, [.. _provided.Keys], descriptors) { Settings = _settings, ImageTime = _options.ImageTime });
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

    private async Task ServeAsync(string contract, int version, OwnedFd connection)
    {
        if (_service.Provides.FirstOrDefault(own => own.Name == contract && own.Version == version) is { } own)
        {
            // Its own contract, which only a service with all contracts can open.
            await AcceptAsync(own, new ServiceCaller(_service.Id, 900, GetPermissions(own)), connection).ConfigureAwait(false);
            return;
        }

        var options = new JsonRpcOptions
        {
            Context = _loop,
            State = new ServiceCaller(_service.Id, 900, []),
            IsTracingEnabled = false,
            OnFailure = failure => _platform.Report("test machine", LogLevel.Error, $"{failure.Method} of the test failed.", failure.Exception),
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

    /// <summary>Finds the values as System does.</summary>
    private void AddSettings()
    {
        foreach (UsedSetting setting in _service.Settings)
        {
            if ((_options.Settings.GetValueOrDefault(setting.Name) ?? setting.Default) is { } value) _settings.Add(setting.Name, value);
        }
        if (_options.Settings.Keys.FirstOrDefault(name => !_service.Settings.Any(setting => setting.Name == name)) is { } unknown)
            throw new ArgumentException($"The service '{_service.Id}' has no setting '{unknown}'. {(_service.Settings.Count == 0 ? "It has none." : $"It has: {string.Join(", ", _service.Settings.Select(static setting => setting.Name))}.")}", "options");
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

    /// <summary>What System does for the service. It runs on the loop of the machine.</summary>
    private sealed class MachineSystem(TestMachine machine) : IMelodySystem
    {
        public Task OpenAsync(string contract, int version, OwnedFd connection, CancellationToken cancellationToken) => machine.ServeAsync(contract, version, connection);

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
    }
}
