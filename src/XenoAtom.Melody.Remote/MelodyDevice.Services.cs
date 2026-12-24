// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Remote;

/// <summary>How a machine has started.</summary>
/// <param name="Status">Its status now. Some services can still start.</param>
/// <param name="Messages">Its warnings and errors since then.</param>
public sealed record MachineStart(DeviceStatus Status, LogEntry[] Messages);

/// <summary>What a change has done to a service.</summary>
/// <param name="Status">The state of the service after it.</param>
/// <param name="Error">Why the service did not start, or <see langword="null"/>.</param>
/// <param name="Messages">What the service and System have written about it since then, 100 messages at most.</param>
public sealed record ServiceChange(ServiceStatus Status, string? Error, LogEntry[] Messages);

/// <summary>What the change of a setting has done.</summary>
/// <param name="Settings">What is at the path after it: the setting, the members of an entry, or nothing when the entry is gone. The <see cref="ServiceSetting.Source"/> tells whether another value counts more, such as one of
/// the kernel command line.</param>
/// <param name="Service">What has happened to the service. It only starts again when it ran with another value.</param>
public sealed record SettingChange(ServiceSetting[] Settings, ServiceChange Service);

/// <summary>Why a service runs or does not run, with what it has said.</summary>
/// <param name="Explanation">What System knows about it.</param>
/// <param name="Messages">Its last messages, 20 at most. One that has come several times is here once, where it came last.</param>
/// <param name="Crash">Its latest crash that has a report, or <see langword="null"/>. It is not always the reason of the last failure, and can be from an earlier boot.</param>
public sealed record ServiceReport(ServiceExplanation Explanation, LogEntry[] Messages, CrashInfo? Crash);

public sealed partial class MelodyDevice
{
    private const int MaxChangeMessages = 100, MaxReportMessages = 20;

    /// <summary>How long a machine that was off needs at most until its log answers.</summary>
    private static readonly TimeSpan s_maxStart = TimeSpan.FromSeconds(60);

    /// <summary>Tells why a service runs or does not run.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What System knows about it, its last messages and its latest crash.</returns>
    /// <exception cref="JsonRpcException">There is no such service, or the machine does not answer.</exception>
    public async Task<ServiceReport> ExplainServiceAsync(string service, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        ServiceExplanation explanation = await Open<IServices>().ExplainAsync(service, cancellationToken).ConfigureAwait(false);
        Task<LogEntry[]> messages = TryReadLogAsync(new LogQuery(Component: service, Count: 10 * MaxReportMessages), cancellationToken);
        Task<CrashInfo?> crash = TryFindCrashAsync(service, cancellationToken);
        IEnumerable<LogEntry> latest = (await messages.ConfigureAwait(false)).AsEnumerable().Reverse().DistinctBy(static entry => (entry.Level, entry.Text, entry.Exception)).Take(MaxReportMessages);
        return new ServiceReport(explanation, [.. latest.Reverse()], await crash.ConfigureAwait(false));
    }

    /// <summary>Starts a service, and waits until it is ready.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What has happened. A service that does not start is an answer too.</returns>
    /// <exception cref="JsonRpcException">There is no such service, or the machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine.</exception>
    public Task<ServiceChange> StartServiceAsync(string service, CancellationToken cancellationToken = default) => ChangeAsync(service, Open<IServices>().StartAsync, cancellationToken);

    /// <summary>Stops a service. It starts again when somebody calls it.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What has happened.</returns>
    /// <exception cref="JsonRpcException">There is no such service, or the machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine.</exception>
    public Task<ServiceChange> StopServiceAsync(string service, CancellationToken cancellationToken = default) => ChangeAsync(service, Open<IServices>().StopAsync, cancellationToken);

    /// <summary>Stops a service, starts it, and waits until it is ready.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What has happened. A service that does not start is an answer too.</returns>
    /// <exception cref="JsonRpcException">There is no such service, or the machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine.</exception>
    public Task<ServiceChange> RestartServiceAsync(string service, CancellationToken cancellationToken = default) => ChangeAsync(service, Open<IServices>().RestartAsync, cancellationToken);

    /// <summary>
    /// Waits until a service or an app does not run and will not start by itself, or does not exist any more, also when the connection breaks meanwhile. The log can get its last messages a moment later.
    /// After it, <see cref="IServices.ExplainAsync"/> tells whether an app has failed or has ended by itself.
    /// </summary>
    /// <param name="service">The id of the service or of the app.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends then.</returns>
    public async Task WaitUntilStoppedAsync(string service, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        while (true)
        {
            try
            {
                await foreach (ServiceStatus[] services in Open<IServices>().WatchAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (Array.Find(services, status => status.Id == service) is null or { State: ServiceState.Stopped or ServiceState.Failed }) return;
                }
            }
            catch (JsonRpcException exception) when (IsLost(exception))
            {
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Changes what this machine sets for a service. A service that runs with another value starts again, and this waits until it is ready.</summary>
    /// <param name="group">The name of the group of settings: the id of the service, such as <c>melody.network</c>, or this id and one more word.</param>
    /// <param name="setting">The path of the setting, such as <c>nameServers</c> or <c>cards/52:54:00:12:34:56/address</c>.</param>
    /// <param name="value">The value as a text, or <see langword="null"/> to go back to the one of the image or of the service.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What has happened. A service that does not start with the value is an answer too: the value is saved all the same.</returns>
    /// <exception cref="JsonRpcException">There is no such group or setting, it cannot have the value, or the machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine.</exception>
    public async Task<SettingChange> ChangeSettingAsync(string group, string setting, string? value, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentException.ThrowIfNullOrEmpty(setting);
        ServiceStatus[] services = await Open<IServices>().ListAsync(cancellationToken).ConfigureAwait(false);
        int end = group.LastIndexOf('.');
        string service = end < 0 || Array.Exists(services, status => status.Id == group) ? group : group[..end];
        ServiceChange change = await ChangeAsync(service, (_, token) => Open<IServices>().ChangeSettingAsync(group, setting, value, token), cancellationToken).ConfigureAwait(false);

        // System writes the hardware address of a card in its usual spelling.
        ServiceSetting[] all = await Open<IServices>().ListSettingsAsync(group, cancellationToken).ConfigureAwait(false);
        ServiceSetting[] changed = FindAt(setting);
        if (changed.Length == 0 && SettingPath.Parse(setting) is { Length: >= 2 } names && TextFormats.TryNormalize(TextFormat.HardwareAddress, names[1], out string address))
        {
            names[1] = address;
            changed = FindAt(SettingPath.Join(names));
        }
        return new SettingChange(changed, change);

        ServiceSetting[] FindAt(string path) => Array.FindAll(all, item => item.Name == path || item.Name.StartsWith($"{path}/", StringComparison.Ordinal));
    }

    /// <summary>Stops all services, and switches the machine off.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the machine has begun to stop.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine.</exception>
    public async Task PowerOffAsync(CancellationToken cancellationToken = default)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Open<IServices>().PowerOffAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception is { MayHaveRun: true, Code: not JsonRpcErrorCodes.DeadlineExceeded })
        {
            // The service that answers ends too, and the connection with it. A machine that has the call and says nothing may not stop, so that is a failure.
        }
    }

    /// <summary>Stops all services, starts the machine again, and waits until it answers.</summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>How it has started.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine, or it does not stop.</exception>
    public async Task<MachineStart> RebootAsync(CancellationToken cancellationToken = default)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        LogPosition before = await GetLogPositionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Open<IServices>().RebootAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception.MayHaveRun)
        {
            // The service that answers ends too, and the connection with it. The start tells whether it has worked.
        }
        return await WaitForStartAsync(before, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Waits until a machine that starts answers.</summary>
    /// <param name="before">The end of the log before it was asked to start again, or <see langword="null"/> when it was off.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>How it has started.</returns>
    /// <exception cref="JsonRpcException">The machine does not come back.</exception>
    /// <exception cref="MelodyDeviceException">It still answers, and has not started again.</exception>
    public async Task<MachineStart> WaitForStartAsync(LogPosition? before = null, CancellationToken cancellationToken = default)
    {
        TimeSpan maxTime = before is null ? s_maxStart : s_maxAbsenceOfSystem;
        for (long start = TimeProvider.System.GetTimestamp(); (await WaitForLogAsync(maxTime, cancellationToken).ConfigureAwait(false))[0].Started == before?.Boot;)
        {
            if (TimeProvider.System.GetElapsedTime(start) > maxTime) throw new MelodyDeviceException($"{Name} has not started again.", $"A service may not end: 'melody services --device {Name}' shows what still runs.");
        }
        return new MachineStart(await GetStatusAsync(cancellationToken).ConfigureAwait(false), await TryReadLogAsync(new LogQuery(Level: LogLevel.Warn, Count: MaxChangeMessages), cancellationToken).ConfigureAwait(false));
    }

    /// <param name="service">The id of the service.</param>
    /// <param name="change">The change.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <param name="startFailed">The code with which the contract of the change says that the service does not start.</param>
    private async Task<ServiceChange> ChangeAsync(string service, Func<string, CancellationToken, Task> change, CancellationToken cancellationToken, int startFailed = ServicesErrorCodes.StartFailed)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        LogPosition before = await GetLogPositionAsync(cancellationToken).ConfigureAwait(false);
        string? error = null;
        try
        {
            await change(service, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception.Code == startFailed)
        {
            error = exception.Message;
        }
        catch (JsonRpcException exception) when (exception is { MayHaveRun: true, Code: not JsonRpcErrorCodes.DeadlineExceeded })
        {
            // It is between this PC and System, as melody.devlink, so its end was also the end of the connection. Its state tells the rest.
        }
        ServiceExplanation after = await Open<IServices>().ExplainAsync(service, cancellationToken).ConfigureAwait(false);
        return new ServiceChange(after.Status, error, await ReadNewMessagesAsync(service, before, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Reads the log for an answer that is also useful without it, as when the log itself was stopped.</summary>
    private async Task<LogEntry[]> TryReadLogAsync(LogQuery query, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadLogAsync(query, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException)
        {
            return [];
        }
    }
}
