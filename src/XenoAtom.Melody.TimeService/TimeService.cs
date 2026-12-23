// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.TimeService;

/// <summary>Sets the clock of the machine from the network. See <c>doc/02-services/03-network-and-time.md</c>.</summary>
[MelodyService("melody.time", Start = ServiceStart.Boot)]
[UseNetwork]
[UseKernelRight(KernelRight.SetTime)]
[UseStateDirectory]
[UseSetting(ServersSetting, "Time servers, separated by commas: a name or an address, with a port if it is not 123, such as 'time.example.com, 10.0.0.1:1123, [fd00::1]:123'. Empty: those of DHCP, or time.cloudflare.com.")]
[SetsCondition(Condition)]
[ServiceLimits(MemoryMiB = 64)]
internal sealed class TimeService(ServiceContext context, TimeProvider time, INetwork network) : ITime, IServiceStart, IServiceStop, IDisposable
{
    internal const string Condition = "time.synchronized";
    internal const string ServersSetting = "servers";
    internal const string DefaultServer = "time.cloudflare.com";

    /// <summary>A larger offset is corrected at once.</summary>
    internal static readonly TimeSpan MaxSlowOffset = TimeSpan.FromMilliseconds(128);

    /// <summary>How often <c>last-time</c> is written while nothing happens.</summary>
    internal static readonly TimeSpan SaveInterval = TimeSpan.FromHours(1);

    private static readonly TimeSpan s_questionInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan s_answerTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan s_nameTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Nobody needs more, and DHCP could name hundreds.</summary>
    private const int MaxServerCount = 8;

    // A person looks at another clock and presses a key.
    private static readonly TimeSpan s_errorOfAPerson = TimeSpan.FromSeconds(1);

    private readonly Watched<TimeState> _state = new(new TimeState());
    private readonly TimeSchedule _schedule = new(time);
    private readonly JumpCheck _jump = new(time);
    private readonly LastTimeFile _lastTime = new(context.StateDirectory);
    private readonly Dictionary<TimeServer, string> _problems = [];
    private TimeServer[] _ownServers = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _round;
    private Task? _save;
    private bool _isSaveNeeded;

    /// <summary>Gets the kernel and the sockets.</summary>
    internal ITimePlatform Platform { get; init; } = new LinuxTimePlatform(context);

    /// <summary>
    /// Gets the earliest time that can be right. It is a day before the time of the image, because the clock of the PC that made the last commit can be wrong too, and a right server must not be refused for that.
    /// </summary>
    private DateTimeOffset ImageTime { get; } = context.ImageTime.AddDays(-1);

    /// <summary>What is known of the clock. All of it is lost with a boot, and not with the process.</summary>
    /// <param name="IsKnown">Whether a server or a person has given the time.</param>
    /// <param name="ChangeCount">Grows when the clock is set, so that two such states are never equal.</param>
    internal sealed record TimeState(bool IsKnown = false, bool IsSynchronized = false, string? Server = null, double OffsetMilliseconds = 0, DateTimeOffset? LastAnswer = null, long ChangeCount = 0);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (ReadKept() is { } state) _state.Value = state;
        else SetToLastKnownTime();

        _ownServers = ParseServers(context.GetSetting(ServersSetting)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [], "the setting 'servers'");
        context.RunInBackground(SynchronizeAsync);
        context.RunInBackground(FollowNetworkAsync);
        context.RunInBackground(SaveSometimesAsync);
        return Task.CompletedTask;
    }

    // A restart of the machine then loses no hour.
    public Task StopAsync(CancellationToken cancellationToken) => _state.Value.IsKnown ? SaveAsync() : Task.CompletedTask;

    public void Dispose() => (Platform as IDisposable)?.Dispose();

    public Task<ClockState> GetStateAsync(CancellationToken cancellationToken) => Task.FromResult(CreateClockState(_state.Value));

    public async IAsyncEnumerable<ClockState> WatchStateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (TimeState state in _state.WatchAsync(cancellationToken)) yield return CreateClockState(state);
    }

    public async Task SetTimeAsync(DateTimeOffset value, CancellationToken cancellationToken)
    {
        if (value < ImageTime) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"{Format(value)} is before the build of this Melody, {Format(ImageTime)}.");
        DateTimeOffset before = time.GetUtcNow();
        LinuxResult result = Platform.SetClock(value);
        if (result.Error == LinuxError.InvalidArgument) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The clock cannot have the time {Format(value)}.");
        if (result.IsError) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The kernel does not set the clock: {result.Error}.");

        // Only then does the kernel write the hardware clock too.
        LinuxResult adjusted = Platform.AdjustClock(TimeSpan.Zero, s_errorOfAPerson);
        if (adjusted.IsError) context.Log.Warn($"The kernel does not write the hardware clock: {adjusted.Error}.");
        context.Log.Info($"The clock was set from {Format(before)} to {Format(value)} by {ServiceCaller.Current?.Component ?? "nobody"}.");

        // The person is right, and so is the next server, however far away it is. It is asked at once.
        _jump.Reset();
        _schedule.AskNow();
        OnChanged();
        await SetStateAsync(new TimeState(IsKnown: true, ChangeCount: _state.Value.ChangeCount + 1), isSaveNeeded: true);
    }

    /// <summary>Asks one server after the other, for ever.</summary>
    private async Task SynchronizeAsync(CancellationToken stopping)
    {
        // The conditions of the process before are lost.
        if (_state.Value.IsSynchronized) await context.SetConditionAsync(Condition, true, stopping);

        while (true)
        {
            Task changed = _changed.Task;
            if (_schedule.GetNext(out TimeSpan delay) is not { } server)
            {
                using var isOver = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                await Task.WhenAny(Task.Delay(delay, time, isOver.Token), changed);
                await isOver.CancelAsync();
                stopping.ThrowIfCancellationRequested();
                continue;
            }

            using var round = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            _round = round;
            try
            {
                await AskAsync(server, round.Token);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                // The network is another one now.
            }
            finally
            {
                _round = null;
            }
        }
    }

    /// <summary>Ends the wait for the next question.</summary>
    private void OnChanged()
    {
        _changed.TrySetResult();
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private async Task AskAsync(TimeServer server, CancellationToken cancellationToken)
    {
        var filter = new ClockFilter(time, ImageTime);
        string? failure = null;
        try
        {
            using ITimeConnection connection = await ConnectAsync(server, cancellationToken);
            await AskQuestionsAsync(connection, filter, cancellationToken);
        }
        catch (SocketException exception)
        {
            failure = exception.Message;
        }
        catch (TimeoutException)
        {
            failure = "nobody knows the address of this name";
        }

        // From here on without an await until the schedule knows the result, because the network can change at each one.
        cancellationToken.ThrowIfCancellationRequested();
        if (filter.IsRefusal)
        {
            _schedule.OnRefusal();
            Report(server, "it does not want to be asked. It is left alone for an hour");
            return;
        }
        if (filter.Best is not { } answer)
        {
            _schedule.OnFailure();
            Report(server, filter.Problem ?? failure ?? "it does not answer");
            return;
        }
        if (!TryCorrect(server, answer, out TimeState? state, out bool hasJumped)) return;

        bool isFirst = !_state.Value.IsSynchronized;
        if (_problems.Remove(server)) context.Log.Info($"The time server {server.ToString()} can be used again.");
        await SetStateAsync(state, isSaveNeeded: isFirst || hasJumped);
    }

    private async Task<ITimeConnection> ConnectAsync(TimeServer server, CancellationToken cancellationToken)
    {
        // Nobody waits for a lookup that takes too long, also not the stop of the service. Its thread ends by itself.
        IPAddress[] addresses = IPAddress.TryParse(server.Host, out IPAddress? literal) ? [literal] : await Platform.FindAddressesAsync(server.Host).WaitAsync(s_nameTimeout, time, cancellationToken);

        // Often the first one is an IPv6 address, and the network has no way to it.
        SocketException? failure = null;
        for (int i = 0; i < addresses.Length; i++)
        {
            try
            {
                return Platform.Connect(addresses[(_schedule.PassCount + i) % addresses.Length], server.Port);
            }
            catch (SocketException exception)
            {
                failure = exception;
            }
        }
        throw failure ?? new SocketException((int)SocketError.NoData);
    }

    private async Task AskQuestionsAsync(ITimeConnection connection, ClockFilter filter, CancellationToken cancellationToken)
    {
        using var isOver = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task sent = SendQuestionsAsync(connection, filter, isOver.Token);
        Task received = ReadAnswersAsync(connection, filter, isOver.Token);
        await Task.WhenAny(sent, received);
        await isOver.CancelAsync();
        try
        {
            await Task.WhenAll(sent, received);
        }
        catch (OperationCanceledException)
        {
            // One of them always waits when the other one has ended.
        }
    }

    /// <summary>Sends all questions, then waits until it is too late for an answer.</summary>
    private async Task SendQuestionsAsync(ITimeConnection connection, ClockFilter filter, CancellationToken cancellationToken)
    {
        for (int i = 0; i < ClockFilter.QuestionCount; i++)
        {
            if (i > 0) await Task.Delay(s_questionInterval, time, cancellationToken);
            await connection.SendAsync(filter.CreateQuestion(), cancellationToken);
        }
        await Task.Delay(s_answerTimeout, time, cancellationToken);
    }

    private static async Task ReadAnswersAsync(ITimeConnection connection, ClockFilter filter, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[1024];
        while (!filter.IsOver)
        {
            int length = await connection.ReceiveAsync(buffer, cancellationToken);
            filter.Read(buffer.AsSpan(0, length));
        }
    }

    /// <summary>Corrects the clock with an answer, and tells the schedule.</summary>
    /// <returns><see langword="false"/> if the answer has to wait for a second one, or the kernel refuses.</returns>
    private bool TryCorrect(TimeServer server, ClockAnswer answer, [NotNullWhen(true)] out TimeState? state, out bool hasJumped)
    {
        state = null;
        DateTimeOffset before = time.GetUtcNow();
        DateTimeOffset now = answer.GetNow(time);
        TimeSpan offset = now - before;
        hasJumped = offset.Duration() > MaxSlowOffset;
        if (hasJumped && _state.Value.IsSynchronized && !_jump.IsAllowed(server, answer, _schedule.ServerCount == 1, out string? problem))
        {
            _schedule.OnFailure();
            if (problem is not null) context.Log.Warn(problem);
            return false;
        }

        LinuxResult result = LinuxResult.Success;
        if (hasJumped) result = Platform.SetClock(now);
        if (result.IsSuccess) result = Platform.AdjustClock(hasJumped ? TimeSpan.Zero : offset, answer.RoundTrip / 2);
        if (result.IsError)
        {
            _schedule.OnFailure();
            Report(server, "the kernel does not correct the clock", $": {result.Error}");
            return false;
        }

        _schedule.OnAnswer(hasJumped);
        if (!hasJumped && _jump.Server is { } other && other != server) Report(other, $"its time is wrong, because {server} says that the clock is right");
        _jump.Reset();
        if (hasJumped) context.Log.Info($"The clock was set from {Format(before)} to {Format(now)}, the time of {server.ToString()}.");
        else if (!_state.Value.IsSynchronized) context.Log.Info($"The clock is right: {offset.TotalMilliseconds:0.0} ms behind {server.ToString()}.");
        state = new TimeState(IsKnown: true, IsSynchronized: true, server.ToString(), Math.Round(offset.TotalMilliseconds, 3), now, _state.Value.ChangeCount + (hasJumped ? 1 : 0));
        return true;
    }

    /// <summary>Changes the state for the clients, for services that wait for the condition, and for the next process.</summary>
    private async Task SetStateAsync(TimeState state, bool isSaveNeeded)
    {
        bool isConditionChanged = state.IsSynchronized != _state.Value.IsSynchronized;
        _state.Value = state;
        if (isSaveNeeded) context.RunInBackground(_ => SaveAsync());

        // The token of a client must not leave one of them behind.
        if (isConditionChanged) await context.SetConditionAsync(Condition, state.IsSynchronized, context.Stopping);
        await KeepStateAsync();
    }

    private async Task KeepStateAsync()
    {
        try
        {
            await Platform.KeepAsync(JsonSerializer.SerializeToUtf8Bytes(_state.Value, TimeStateJson.Default.TimeState));
        }
        catch (Exception exception) when (exception is LinuxException or JsonRpcException)
        {
            context.Log.Warn(exception, $"The next process of this service will not know that the clock is right.");
        }
    }

    private TimeState? ReadKept()
    {
        try
        {
            return Platform.ReadKept() is { } content ? JsonSerializer.Deserialize(content, TimeStateJson.Default.TimeState) : null;
        }
        catch (Exception exception) when (exception is LinuxException or JsonException)
        {
            context.Log.Warn(exception, $"What the process before has kept cannot be read.");
            return null;
        }
    }

    /// <summary>
    /// After the start of a machine with an empty battery, the clock is years behind. The build of the image and the last known time are both in the past, so the later one is better.
    /// It does not count as known: a server can go back behind it, for example when the last known time was wrong.
    /// </summary>
    private void SetToLastKnownTime()
    {
        DateTimeOffset? last = null;
        try
        {
            last = _lastTime.Read();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            context.Log.Warn(exception, $"The last known time cannot be read.");
        }

        if (last > ImageTime && TrySetLaterTime(last.Value, "the last known time")) return;
        TrySetLaterTime(ImageTime, "the build of this Melody");
    }

    /// <returns><see langword="false"/> if the kernel refuses the time.</returns>
    private bool TrySetLaterTime(DateTimeOffset value, string name)
    {
        DateTimeOffset before = time.GetUtcNow();
        if (before >= value) return true;
        LinuxResult result = Platform.SetClock(value);
        if (result.IsSuccess) context.Log.Warn($"The clock was at {Format(before)}. It goes on from {name}, {Format(value)}, until a server answers.");
        else context.Log.Error($"The clock is at {Format(before)}, and the kernel does not set it to {name}, {Format(value)}: {result.Error}.");
        return result.IsSuccess;
    }

    private async Task SaveSometimesAsync(CancellationToken stopping)
    {
        while (true)
        {
            await Task.Delay(SaveInterval, time, stopping);

            // The clock of a machine that nobody has told the time can have any time, also one far in the future.
            if (_state.Value.IsKnown) await SaveAsync();
        }
    }

    /// <summary>Writes the time to <c>last-time</c>. When this is already under way, it is written once more.</summary>
    private Task SaveAsync()
    {
        _isSaveNeeded = true;
        if (_save is null or { IsCompleted: true }) _save = SaveWhileNeededAsync();
        return _save;
    }

    private async Task SaveWhileNeededAsync()
    {
        while (_isSaveNeeded)
        {
            _isSaveNeeded = false;
            DateTimeOffset now = time.GetUtcNow();
            try
            {
                // The disk can take long.
                await Task.Run(() => _lastTime.Write(now));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                context.Log.Warn(exception, $"The last known time cannot be written.");
            }
        }
    }

    /// <summary>Follows the network. When its service has a problem, the last known state counts until it is back.</summary>
    private async Task FollowNetworkAsync(CancellationToken stopping)
    {
        TimeSpan retry = TimeSchedule.FirstRetry;
        bool isReported = false;
        while (true)
        {
            try
            {
                await foreach (NetworkState state in network.WatchStateAsync(stopping))
                {
                    retry = TimeSchedule.FirstRetry;
                    isReported = false;
                    OnNetwork(state);
                }
            }
            catch (JsonRpcException exception)
            {
                if (!isReported) context.Log.Warn($"The state of the network is not known: {exception.Message}");
                isReported = true;
            }
            await Task.Delay(retry, time, stopping);
            retry = retry * 2 < TimeSchedule.LastRetry ? retry * 2 : TimeSchedule.LastRetry;
        }
    }

    private void OnNetwork(NetworkState state)
    {
        TimeServer[] servers = _ownServers;
        if (servers.Length == 0) servers = ParseServers(state.TimeServers, "DHCP");
        if (servers.Length == 0) servers = [new TimeServer(DefaultServer, TimeServer.DefaultPort)];
        if (!_schedule.SetNetwork(state.IsOnline, servers)) return;
        _problems.Clear();
        _jump.Reset();
        _round?.Cancel();
        OnChanged();
    }

    /// <summary>Reads the servers that a person or a stranger has named. The wrong ones are left out.</summary>
    private TimeServer[] ParseServers(string[] entries, string source)
    {
        var servers = new List<TimeServer>();
        foreach (string entry in entries)
        {
            if (!TimeServer.TryParse(entry, out TimeServer? server)) context.Log.Warn($"'{entry}' in {source} is not a time server such as 'time.example.com', '10.0.0.1:123' or '[fd00::1]:123'. It is not used.");
            else if (!servers.Contains(server) && servers.Count < MaxServerCount) servers.Add(server);
        }
        return [.. servers];
    }

    /// <summary>Tells why a server is not used, once for each reason.</summary>
    private void Report(TimeServer server, string reason, string details = "")
    {
        if (_problems.TryGetValue(server, out string? last) && last == reason) return;
        _problems[server] = reason;
        context.Log.Warn($"The time server {server.ToString()} is not used: {reason}{details}.");
    }

    private ClockState CreateClockState(TimeState state) => new(time.GetUtcNow(), state.IsSynchronized, state.Server, state.OffsetMilliseconds, state.LastAnswer);

    /// <summary>Writes a time for the log.</summary>
    internal static string Format(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + "Z";
}

[JsonSerializable(typeof(TimeService.TimeState))]
internal sealed partial class TimeStateJson : JsonSerializerContext;
