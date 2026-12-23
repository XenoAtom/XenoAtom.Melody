// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.DevicesService;

/// <summary>
/// Finds the devices of the machine, loads their drivers, and sets the owner, the mode and the links of their files in <c>/dev</c>.
/// </summary>
/// <remarks>
/// <para>The loop only waits for events and clients. The <see cref="DeviceWorker"/> does the rest on another thread, one step at a time, because a driver can take seconds. A state is published after its step,
/// so all its devices have their final owner and mode.</para>
/// <para>The service is ready at once, and its methods wait for the first pass over all devices. The pass ends after <see cref="FirstPassLimit"/> at the latest: what a driver does later comes as events.</para>
/// </remarks>
[MelodyService("melody.devices", Start = ServiceStart.Boot)]
[UseKernelRight(KernelRight.LoadModules)]
[UseKernelRight(KernelRight.ManageDevices)]
[SetsCondition("devices.ready")]
internal sealed class DevicesService(ServiceContext context, ILog? kernelLog) : IDevices, IServiceStart
{
    /// <summary>System waits 10 seconds for <c>devices.ready</c>, from the start of the process.</summary>
    internal static readonly TimeSpan FirstPassLimit = TimeSpan.FromSeconds(8);

    /// <summary>The first pass has ended when no event comes for so long: the device behind a new driver appears a little later.</summary>
    internal static readonly TimeSpan QuietTime = TimeSpan.FromMilliseconds(100);

    private readonly Watched<DeviceTable> _devices = new(DeviceTable.Empty);
    private readonly TaskCompletionSource _firstPass = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DeviceDetails _details = null!;

    /// <summary>Gets the access to the devices. A test replaces it.</summary>
    internal DeviceMachine Machine { get => field ??= DeviceMachine.Get(context); init; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        DeviceMachine machine = Machine;
        var worker = new DeviceWorker(machine, context.Log);
        _details = new DeviceDetails(machine, () => worker.Modules, kernelLog, context.Time, context.Log);
        context.RunInBackground(stopping => RunAsync(machine, worker, stopping));
        context.RunInBackground(stopping => EndFirstPassAsync(worker, stopping));
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<DeviceEntry> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await _firstPass.Task.WaitAsync(cancellationToken);
        foreach (DeviceEntry device in await _details.CompleteAsync(_devices.Value.GetAll(), cancellationToken)) yield return device;
    }

    public async IAsyncEnumerable<DeviceEntry[]> WatchAsync(string subsystem, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await _firstPass.Task.WaitAsync(cancellationToken);
        DeviceList? last = null;
        await foreach (DeviceTable table in _devices.WatchAsync(cancellationToken))
        {
            // An event makes a new list, also when it changes nothing in it.
            DeviceList list = table.Get(subsystem);
            if (ReferenceEquals(list, last)) continue;
            last = list;

            // A part of the devices would look like all of them.
            DeviceEntry[] devices = await _details.CompleteAsync(list.Devices, cancellationToken);
            if (!DeviceList.FitInMessage(devices))
                throw new JsonRpcException(JsonRpcErrorCodes.Exhausted, $"The {devices.Length} devices of '{subsystem}' do not fit in one message. {nameof(IDevices.ListAsync)} gives them one by one.");
            yield return devices;
        }
    }

    private async Task RunAsync(DeviceMachine machine, DeviceWorker worker, CancellationToken stopping)
    {
        long start = context.Time.GetTimestamp();
        await RunStepAsync(worker.ReadDevices);
        await RunStepAsync(worker.LoadDrivers);
        while (true)
        {
            // Without an event, a loss of events still waits for its turn.
            TimeSpan limit = !_firstPass.Task.IsCompleted ? QuietTime : worker.HasLostEvents ? DeviceWorker.LossInterval : Timeout.InfiniteTimeSpan;
            if (await WaitForEventsAsync(machine, limit, stopping) || worker.HasLostEvents) await RunStepAsync(worker.HandleEvents);
            else if (_firstPass.TrySetResult())
                context.Log.Info($"Found {_devices.Value.Count} devices in {(long)context.Time.GetElapsedTime(start).TotalMilliseconds} ms.");
        }

        async Task RunStepAsync(Func<DeviceTable> step) => _devices.Value = await Task.Run(step).WaitAsync(stopping);
    }

    /// <summary>Sets the condition when the first pass has ended, or takes too long.</summary>
    private async Task EndFirstPassAsync(DeviceWorker worker, CancellationToken stopping)
    {
        try
        {
            await _firstPass.Task.WaitAsync(FirstPassLimit, context.Time, stopping);
        }
        catch (TimeoutException)
        {
            // What was found until now has its owner and mode.
            if (_firstPass.TrySetResult())
                context.Log.Warn($"The first pass over the devices did not end in {FirstPassLimit.TotalSeconds:0} s, and goes on. {worker.DescribeDrivers()}");
        }

        await context.SetConditionAsync("devices.ready", true, stopping);
    }

    /// <summary>Waits for events, and returns whether there are some.</summary>
    private async Task<bool> WaitForEventsAsync(DeviceMachine machine, TimeSpan limit, CancellationToken stopping)
    {
        using var timeout = new CancellationTokenSource(limit, context.Time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stopping, timeout.Token);
        try
        {
            await machine.WaitForEventsAsync(either.Token);
            return true;
        }
        catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
        {
            return false;
        }
    }
}
