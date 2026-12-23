// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using XenoAtom.Melody.Services.Testing;

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>What the service sees of the machine: the devices with their files, and System with its power.</summary>
internal sealed class FakeMachine : IDisposable
{
    private readonly ConcurrentDictionary<string, LinuxResult<IInputFile>> _files = [];
    private readonly Func<ServiceContext, string, LinuxResult<IInputFile>> _openFile = InputDevices.OpenFile;
    private int _lastDevice;

    internal FakeMachine() =>
        InputDevices.OpenFile = (_, file) =>
        {
            Opened.Enqueue(file);
            return _files.TryGetValue(file, out LinuxResult<IInputFile> opened) ? opened : LinuxError.NoSuchFileOrDirectory;
        };

    internal FakeDevices Devices { get; } = new();

    internal FakeServices Services { get; } = new();

    /// <summary>Gets each attempt to open a file.</summary>
    internal ConcurrentQueue<string> Opened { get; } = [];

    internal Task<TestMachine> StartAsync(TimeProvider? time = null, Action<string>? output = null) =>
        TestMachine.StartAsync<InputService>(new TestMachineOptions { Provide = [Devices, Services], Time = time, Output = output });

    /// <summary>Adds a device, and tells the service.</summary>
    internal DeviceEntry Plug(string file, FakeInputFile device) => Plug(file, LinuxResult<IInputFile>.Success(device));

    internal DeviceEntry Plug(string file, LinuxResult<IInputFile> opened)
    {
        SetFile(file, opened);
        var entry = new DeviceEntry($"/devices/input{++_lastDevice}/{file}", "input", $"Device {_lastDevice}", null, null, file);
        Devices.Set([.. Devices.State, entry]);
        return entry;
    }

    internal void SetFile(string file, LinuxResult<IInputFile> opened) => _files[file] = opened;

    public void Dispose() => InputDevices.OpenFile = _openFile;
}

/// <summary>The service <c>melody.devices</c>.</summary>
internal sealed class FakeDevices : IDevices
{
    private readonly Watched<DeviceEntry[]> _state = new([]);
    private TaskCompletionSource<Exception> _failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _watches;

    internal DeviceEntry[] State => _state.Value;

    /// <summary>Gets how often somebody has begun to watch.</summary>
    internal int Watches => Volatile.Read(ref _watches);

    internal void Set(params DeviceEntry[] state) => _state.Value = state;

    /// <summary>Ends the streams with an error. The next ones work.</summary>
    internal void Fail(string message) => Interlocked.Exchange(ref _failure, new(TaskCreationOptions.RunContinuationsAsynchronously)).SetResult(new JsonRpcException(JsonRpcErrorCodes.WrongState, message));

    public IAsyncEnumerable<DeviceEntry> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public async IAsyncEnumerable<DeviceEntry[]> WatchAsync(string subsystem, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Assert.AreEqual("input", subsystem);
        Interlocked.Increment(ref _watches);
        Task<Exception> failure = _failure.Task;
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using IAsyncEnumerator<DeviceEntry[]> states = _state.WatchAsync(ended.Token).GetAsyncEnumerator(CancellationToken.None);
        while (true)
        {
            Task<bool> next = states.MoveNextAsync().AsTask();
            if (await Task.WhenAny(next, failure) == failure)
            {
                // The stream can only be left when nothing waits for it.
                await ended.CancelAsync();
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
                throw await failure;
            }

            if (!await next) yield break;
            yield return states.Current;
        }
    }
}

/// <summary>What the service needs of System.</summary>
internal sealed class FakeServices : IServices
{
    private int _powerOffs, _restarts;

    /// <summary>Gets how often the machine was asked to switch off.</summary>
    internal int PowerOffs => Volatile.Read(ref _powerOffs);

    /// <summary>Gets how often the machine was asked to restart.</summary>
    internal int Restarts => Volatile.Read(ref _restarts);

    /// <summary>Gets or sets what the call does.</summary>
    internal Func<Task> OnPowerOff { get; set; } = static () => Task.CompletedTask;

    public Task PowerOffAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _powerOffs);
        return OnPowerOff();
    }

    public Task RebootAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _restarts);
        return Task.CompletedTask;
    }

    public Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public IAsyncEnumerable<ServiceStatus[]> WatchAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StartAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StopAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task RestartAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<ServiceSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task StartGenerationAsync(string? generation, CancellationToken cancellationToken) => throw new NotSupportedException();
}
