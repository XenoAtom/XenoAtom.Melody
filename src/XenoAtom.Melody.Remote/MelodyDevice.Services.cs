// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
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

    /// <summary>The largest <see cref="LogQuery.Count"/>.</summary>
    private const int MaxLogCount = 1000;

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

    /// <summary>Reads the latest messages of the log that match.</summary>
    /// <param name="query">Which messages.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The messages, in the order of their time.</returns>
    /// <exception cref="JsonRpcException">The log does not know the boot, or the machine does not answer.</exception>
    public async Task<LogEntry[]> ReadLogAsync(LogQuery query, CancellationToken cancellationToken = default)
    {
        var entries = new List<LogEntry>();
        await foreach (LogEntry entry in Open<ILog>().QueryAsync(query, cancellationToken).ConfigureAwait(false)) entries.Add(entry);
        return [.. entries];
    }

    /// <summary>
    /// Gives the latest messages that match, and then each new one. It goes on when the connection breaks or the machine starts again, with the messages that were written meanwhile, 1000 at most.
    /// </summary>
    /// <param name="query">Which messages. <see cref="LogQuery.Boot"/> has to be 0.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The messages.</returns>
    /// <exception cref="JsonRpcException">The machine does not come back.</exception>
    public async IAsyncEnumerable<LogEntry> FollowLogAsync(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        long last = -1;
        while (true)
        {
            await using (IAsyncEnumerator<LogEntry> entries = Open<ILog>().FollowAsync(last < 0 ? query : query with { Count = MaxLogCount }, cancellationToken).GetAsyncEnumerator(cancellationToken))
            {
                while (true)
                {
                    try
                    {
                        if (!await entries.MoveNextAsync().ConfigureAwait(false)) yield break;
                    }
                    catch (JsonRpcException exception) when (exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded or JsonRpcErrorCodes.Exhausted)
                    {
                        break;
                    }
                    if (entries.Current.Id <= last) continue; // The caller has it already.
                    last = entries.Current.Id;
                    yield return entries.Current;
                }
            }
            await WaitUntilItAnswersAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Gives what a service writes and what System writes about it, and goes on as <see cref="FollowLogAsync"/> does.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="after">Only messages with a higher <see cref="LogEntry.Id"/>, such as the one that <see cref="GetLastLogIdAsync"/> has given before a change.</param>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>The messages.</returns>
    /// <exception cref="JsonRpcException">The machine does not come back.</exception>
    public async IAsyncEnumerable<LogEntry> FollowServiceAsync(string service, long after, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        await foreach (LogEntry entry in FollowLogAsync(new LogQuery(Count: MaxLogCount), cancellationToken).ConfigureAwait(false))
        {
            if (entry.Id > after && IsAbout(entry, service)) yield return entry;
        }
    }

    /// <summary>Gets the number of the last message of the log, to see later what is new.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Its <see cref="LogEntry.Id"/>, or 0 when there is no message or no log.</returns>
    public async Task<long> GetLastLogIdAsync(CancellationToken cancellationToken = default) => (await TryReadLogAsync(new LogQuery(Count: 1), cancellationToken).ConfigureAwait(false)).LastOrDefault()?.Id ?? 0;

    private static bool IsAbout(LogEntry entry, string service) => entry.Component == service || (entry.Component == SystemComponent && entry.Text.Contains(service, StringComparison.Ordinal));

    private async Task WaitUntilItAnswersAsync(CancellationToken cancellationToken)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (true)
        {
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
            try
            {
                await ReadLogAsync(new LogQuery(Count: 1), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (JsonRpcException exception) when (exception.Code is JsonRpcErrorCodes.Unavailable or JsonRpcErrorCodes.DeadlineExceeded && TimeProvider.System.GetElapsedTime(start) < s_maxAbsence)
            {
            }
        }
    }

    private async Task<ServiceChange> ChangeAsync(string service, Func<string, CancellationToken, Task> change, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        long last = await GetLastLogIdAsync(cancellationToken).ConfigureAwait(false);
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
        LogEntry[] messages = await TryReadLogAsync(new LogQuery(Count: MaxLogCount), cancellationToken).ConfigureAwait(false);
        return new ServiceChange(after.Status, error,
            [.. messages.Where(entry => entry.Id > last && IsAbout(entry, service)).TakeLast(MaxChangeMessages)]);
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
