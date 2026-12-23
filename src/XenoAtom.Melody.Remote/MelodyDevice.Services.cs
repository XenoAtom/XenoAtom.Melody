// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>What a change has done to a service.</summary>
/// <param name="Status">The state of the service after it.</param>
/// <param name="Error">Why the service did not start, or <see langword="null"/>.</param>
/// <param name="Messages">What the service and System have written about it since then, 100 messages at most.</param>
public sealed record ServiceChange(ServiceStatus Status, string? Error, LogEntry[] Messages);

/// <summary>Why a service runs or does not run, with what it has said.</summary>
/// <param name="Explanation">What System knows about it.</param>
/// <param name="Messages">Its last messages, 20 at most.</param>
public sealed record ServiceReport(ServiceExplanation Explanation, LogEntry[] Messages);

public sealed partial class MelodyDevice
{
    private const int MaxChangeMessages = 100;

    /// <summary>Tells why a service runs or does not run.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What System knows about it, and its last messages.</returns>
    /// <exception cref="JsonRpcException">There is no such service, or the machine does not answer.</exception>
    public async Task<ServiceReport> ExplainServiceAsync(string service, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        ServiceExplanation explanation = await Open<IServices>().ExplainAsync(service, cancellationToken).ConfigureAwait(false);
        return new ServiceReport(explanation, await TryReadLogAsync(new LogQuery(Component: service, Count: 20), cancellationToken).ConfigureAwait(false));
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

    /// <summary>Switches the machine off, or starts it again.</summary>
    /// <param name="startsAgain">Whether it starts again.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the machine has begun to stop.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed the machine.</exception>
    public async Task StopMachineAsync(bool startsAgain, CancellationToken cancellationToken = default)
    {
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        IServices services = Open<IServices>();
        await (startsAgain ? services.RebootAsync(cancellationToken) : services.PowerOffAsync(cancellationToken)).ConfigureAwait(false);
    }

    private async Task<ServiceChange> ChangeAsync(string service, Func<string, CancellationToken, Task> change, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        LogPosition before = await GetLogPositionAsync(cancellationToken).ConfigureAwait(false);
        string? error = null;
        try
        {
            await change(service, cancellationToken).ConfigureAwait(false);
        }
        catch (JsonRpcException exception) when (exception.Code == ServicesErrorCodes.StartFailed)
        {
            error = exception.Message;
        }
        ServiceExplanation after = await Open<IServices>().ExplainAsync(service, cancellationToken).ConfigureAwait(false);
        (DateTimeOffset boot, LogEntry[] messages) = await TryReadBootAsync(cancellationToken).ConfigureAwait(false);
        return new ServiceChange(after.Status, error, [.. messages.Where(entry => (boot != before.Boot || entry.Id > before.Id) && IsAbout(entry, service)).TakeLast(MaxChangeMessages)]);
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
