// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Drawing;
using System.Threading.Channels;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Surfaces;

namespace XenoAtom.Melody.Dashboard;

/// <summary>
/// Shows what the machine does. Each source of the <see cref="DashboardState"/> has a method that waits for its changes, and another one draws the picture after a change. So nothing runs while
/// nothing changes, except once a minute for the time.
/// </summary>
internal sealed class DashboardApp
{
    private const int MaxMessages = 200;

    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(1);

    private readonly AppSurface _surface;
    private readonly IServices _services;
    private readonly ILog _log;
    private readonly INetwork _network;
    private readonly ITime _time;
    private readonly IMachine _machine;
    private readonly IDevlink? _devlink;
    private readonly TimeProvider _clock;
    private readonly CancellationToken _ended;

    // One change that waits is enough: the next picture shows all of them.
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Lock _gate = new();
    private DashboardState _state = new();

    private DashboardApp(MelodyClient melody, AppSurface surface, TimeProvider clock, CancellationToken ended)
    {
        _surface = surface;
        _services = melody.Open<IServices>();
        _log = melody.Open<ILog>();
        _network = melody.Open<INetwork>();
        _time = melody.Open<ITime>();
        _machine = melody.Open<IMachine>();
        _devlink = melody.OpenIfAvailable<IDevlink>(); // Only a development image has it.
        _clock = clock;
        _ended = ended;
    }

    /// <summary>Runs the app until the display or System wants its end.</summary>
    /// <param name="melody">The services.</param>
    /// <param name="clock">The clock, or <see langword="null"/> for the one of the machine.</param>
    /// <exception cref="OperationCanceledException">System wants the app to end.</exception>
    internal static async Task RunAsync(MelodyClient melody, TimeProvider? clock = null)
    {
        await using AppSurface surface = await AppSurface.CreateAsync(melody, new SurfaceOptions("Dashboard"));
        using var swapchain = new PixelSwapchain(surface);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(melody.Stopping);
        var app = new DashboardApp(melody, surface, clock ?? TimeProvider.System, ended.Token);
        Task[] parts = [app.ReadEventsAsync(), app.FollowServicesAsync(), app.FollowMessagesAsync(), app.FollowNetworkAsync(), app.FollowTimeAsync(), app.FollowTimeZoneAsync(), app.DrawAsync(swapchain), .. app._devlink is { } devlink ? [app.FollowPcsAsync(devlink)] : (Task[])[]];

        // The events end when the user closes the dashboard. Everything else ends only with a failure.
        Task first = await Task.WhenAny(parts);
        await ended.CancelAsync();
        await surface.DisposeAsync(); // Ends the wait for the screen.
        await Task.WhenAll(parts).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await first;
    }

    private async Task DrawAsync(PixelSwapchain swapchain)
    {
        while (true)
        {
            await _changes.Reader.ReadAsync(_ended);
            PixelFrame? frame;
            do frame = await swapchain.BeginAsync();
            while (frame is null); // There was an event, which ReadEventsAsync reads.

            _changes.Reader.TryRead(out _); // This picture shows also what has changed during the wait.
            DashboardView.Draw(new Canvas(frame.Pixels, frame.Width, frame.Height), GetState());
            swapchain.Present();
        }
    }

    private async Task FollowServicesAsync()
    {
        while (true)
        {
            try
            {
                await foreach (ServiceStatus[] services in _services.WatchAsync(_ended)) Update(state => state with { Services = services, ServicesFault = null });
            }
            catch (JsonRpcException exception)
            {
                Update(state => state with { Services = [], ServicesFault = exception.Message });
            }
            await Task.Delay(s_retryDelay, _ended);
        }
    }

    private async Task FollowMessagesAsync()
    {
        while (true)
        {
            try
            {
                // Each stream begins with the last messages again.
                var messages = new Queue<LogEntry>();
                await foreach (LogEntry message in _log.FollowAsync(new LogQuery(Level: LogLevel.Info, Count: MaxMessages), _ended))
                {
                    if (messages.Count == MaxMessages) messages.Dequeue();
                    messages.Enqueue(message);
                    Update(state => state with { Messages = [.. messages], MessagesFault = null });
                }
            }
            catch (JsonRpcException exception)
            {
                Update(state => state with { Messages = [], MessagesFault = exception.Message });
            }
            await Task.Delay(s_retryDelay, _ended);
        }
    }

    private async Task FollowNetworkAsync()
    {
        while (true)
        {
            try
            {
                await foreach (NetworkState network in _network.WatchStateAsync(_ended)) Update(state => state with { Address = GetAddress(network) });
            }
            catch (JsonRpcException)
            {
                Update(static state => state with { Address = "" });
            }
            await Task.Delay(s_retryDelay, _ended);
        }
    }

    /// <summary>Gets the address that a person would use: the IPv4 one of the card that leads to other networks, if there is one.</summary>
    private static string GetAddress(NetworkState network)
    {
        string? address = network.Cards.OrderBy(static card => card.Gateway is null).SelectMany(static card => card.Addresses).OrderBy(static address => address.Contains(':')).FirstOrDefault();
        return address?.Split('/')[0] ?? "No network";
    }

    private async Task FollowPcsAsync(IDevlink devlink)
    {
        while (true)
        {
            try
            {
                await foreach (DevlinkSession[] sessions in devlink.WatchSessionsAsync(_ended)) Update(state => state with { Controllers = string.Join(", ", sessions.Select(static session => session.Pc)) });
            }
            catch (JsonRpcException)
            {
                Update(static state => state with { Controllers = "" });
            }
            await Task.Delay(s_retryDelay, _ended);
        }
    }

    private async Task FollowTimeAsync()
    {
        while (true)
        {
            try
            {
                // The clock has another time when somebody has set it, or after a minute.
                await using IAsyncEnumerator<ClockState> settings = _time.WatchStateAsync(_ended).GetAsyncEnumerator(_ended);
                Task<bool> isSet = settings.MoveNextAsync().AsTask();
                while (true)
                {
                    DateTimeOffset now = _clock.GetUtcNow();
                    Update(state => state with { Time = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMinute)) });
                    Task nextMinute = Task.Delay(TimeSpan.FromTicks(TimeSpan.TicksPerMinute - now.Ticks % TimeSpan.TicksPerMinute), _clock, _ended);
                    if (await Task.WhenAny(isSet, nextMinute) == nextMinute && !_ended.IsCancellationRequested) continue;
                    if (!await isSet) break;
                    isSet = settings.MoveNextAsync().AsTask();
                }
            }
            catch (JsonRpcException)
            {
                // The time is still right, and is read again below.
            }
            await Task.Delay(s_retryDelay, _ended);
        }
    }

    private async Task FollowTimeZoneAsync()
    {
        while (true)
        {
            try
            {
                await foreach (MachineState machine in _machine.WatchStateAsync(_ended)) Update(state => state with { Zone = TimeZoneInfo.TryFindSystemTimeZoneById(machine.TimeZone, out TimeZoneInfo? zone) ? zone : TimeZoneInfo.Utc });
            }
            catch (JsonRpcException)
            {
                // The last known one still counts, and is read again below.
            }
            await Task.Delay(s_retryDelay, _ended);
        }
    }

    private async Task ReadEventsAsync()
    {
        NotifyChange(); // The first picture.
        await foreach (SurfaceEvent e in _surface.ReadEventsAsync(_ended))
        {
            if (e.CloseRequested is true) return;
            if (e.Resized is not null)
            {
                Update(static state => state with { Hovered = null });
                NotifyChange(); // The layout also changes when no button was under the pointer.
            }
            if (e.HasFocus is false) Update(static state => state with { Hovered = null, StartFault = null }); // The pointer is in another app.
            if (e.Pointer is { } pointer)
            {
                DashboardButton? hovered = FindButton(pointer);
                Update(state => state with { Hovered = hovered });
            }
            DashboardButton? button = GetState().Hovered;
            _surface.SetCursor(button is null ? CursorShape.Arrow : CursorShape.Hand);
            DashboardButton? chosen = e switch
            {
                { Key: { IsDown: true, IsRepeat: false, Key: KeyNames.Enter or KeyNames.Space } } => DashboardButton.Demo,
                { Key: { IsDown: true, IsRepeat: false, Text: "s" or "S" } } => DashboardButton.Settings,
                { Button: { IsDown: true, Button: PointerButton.Left } } => button,
                _ => null,
            };
            if (chosen is not null) _ = StartAsync(chosen);
        }
    }

    private DashboardButton? FindButton(PointerEvent pointer)
    {
        SurfaceSize size = _surface.Size;
        return Array.Find(DashboardButton.All, button => DashboardView.GetPlace(button, size.Width, size.Height).Contains(new Point((int)pointer.X, (int)pointer.Y)));
    }

    /// <summary>Starts the app of a button. It then has its own surface, which comes to the front.</summary>
    private async Task StartAsync(DashboardButton button)
    {
        // Only the loop of the events calls this.
        DashboardState before = GetState();
        if (before.Starting is not null) return;
        Update(state => state with { Starting = button, StartFault = null });

        // Only a new surface comes to the front by itself.
        string? fault = Array.Exists(before.Services, service => service.Id == button.App && service.State == ServiceState.Ready) ? "This app runs already. Alt+Tab brings it to the front." : null;
        try
        {
            await _services.StartAsync(button.App, _ended);
        }
        catch (JsonRpcException exception)
        {
            fault = exception.Message;
        }
        Update(state => state with { Starting = null, StartFault = fault });
    }

    private DashboardState GetState()
    {
        lock (_gate) return _state;
    }

    private void Update(Func<DashboardState, DashboardState> change)
    {
        lock (_gate)
        {
            DashboardState next = change(_state);
            if (next == _state) return;
            _state = next;
        }
        NotifyChange();
    }

    private void NotifyChange() => _changes.Writer.TryWrite(true);
}
