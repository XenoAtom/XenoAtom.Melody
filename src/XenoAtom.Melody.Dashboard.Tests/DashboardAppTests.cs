// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Drawing;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Services.Tests;
using XenoAtom.Melody.TimeService.Tests;

namespace XenoAtom.Melody.Dashboard.Tests;

/// <summary>The app with a display, services and a log that the test plays.</summary>
[TestClass]
public sealed class DashboardAppTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);
    private static readonly SurfaceEvent s_enter = Key(KeyNames.Enter);

    private readonly FakeDisplay _display = new() { IsAutomatic = true, Size = new SurfaceSize(Samples.Width, Samples.Height) };
    private readonly FakeServices _services = new();
    private readonly FakeLog _log = new();
    private readonly FakeNetwork _network = new(FakeNetwork.Card("10.0.2.2", "10.0.2.15/24"));
    private readonly FakeTime _time = new();
    private readonly FakeSystem _system = new();
    private readonly FakeDevlink _devlink = new();
    private readonly FakeTimeProvider _now = new(Samples.Time);
    private readonly ServiceClock _clock;
    private DashboardState _expected = new() { Address = "10.0.2.15", Time = Samples.Time };

    public DashboardAppTests() => _clock = new ServiceClock(_now);

    [TestInitialize]
    public void Initialize() => LinuxOnly.Require(); // The images are descriptors.

    [TestMethod]
    public Task Services_AndMessages_AreShownWhenTheyChange() => RunAsync(async () =>
    {
        _services.Send(Samples.Service("melody.log"));
        await ExpectAsync(state => state with { Services = [Samples.Service("melody.log")] });
        _log.Send(Samples.Message("one"));
        _log.Send(Samples.Message("two"));
        await ExpectAsync(state => state with { Messages = [Samples.Message("one"), Samples.Message("two")] });
        _services.Send(Samples.Service("melody.log", ServiceState.Backoff));
        await ExpectAsync(state => state with { Services = [Samples.Service("melody.log", ServiceState.Backoff)] });
    });

    [TestMethod]
    public Task LogThatFails_IsReadAgain() => RunAsync(async () =>
    {
        _log.Send(Samples.Message("one"));
        await ExpectAsync(state => state with { Messages = [Samples.Message("one")] });
        _log.Fail("The reader was too slow.");
        await ExpectAsync(state => state with { Messages = [], MessagesFault = "The reader was too slow." });
        _log.Send(Samples.Message("two"));
        await ExpectAsync(state => state with { Messages = [Samples.Message("two")], MessagesFault = null });
    });

    [TestMethod]
    public Task Address_IsTheOneThatOtherNetworksSee() => RunAsync(async () =>
    {
        _network.Send();
        await ExpectAsync(state => state with { Address = "No network" });
        _network.Send(FakeNetwork.Card(null, "192.168.7.1/24"), FakeNetwork.Card("10.0.2.2", "fe80::1/64", "10.0.2.15/24"));
        await ExpectAsync(state => state with { Address = "10.0.2.15" });
        _network.Send(FakeNetwork.Card(null, "fe80::1/64"));
        await ExpectAsync(state => state with { Address = "fe80::1" });
    });

    [TestMethod]
    public Task Pc_IsShownWhileItIsConnected() => RunAsync(async () =>
    {
        _devlink.Send("DESK");
        await ExpectAsync(state => state with { Controllers = "DESK" });
        _devlink.Send("DESK", "laptop");
        await ExpectAsync(state => state with { Controllers = "DESK, laptop" });
        _devlink.Send();
        await ExpectAsync(state => state with { Controllers = "" });
    });

    [TestMethod]
    public Task Time_ChangesWithEachMinute_AndWhenTheClockIsSet() => RunAsync(async () =>
    {
        // It was 05:17:32.
        await WaitForWaitAsync(TimeSpan.FromSeconds(28));
        _now.Advance(TimeSpan.FromSeconds(28));
        await ExpectAsync(state => state with { Time = Samples.Time.AddMinutes(1) });
        await WaitForWaitAsync(TimeSpan.FromMinutes(1));
        _now.AdjustTime(new DateTimeOffset(2026, 12, 23, 9, 30, 45, TimeSpan.Zero));
        _time.SendSet(_now.GetUtcNow());
        await ExpectAsync(state => state with { Time = new DateTimeOffset(2026, 12, 23, 9, 30, 0, TimeSpan.Zero) });
        await WaitForWaitAsync(TimeSpan.FromSeconds(15));
        _now.Advance(TimeSpan.FromSeconds(15));
        await ExpectAsync(state => state with { Time = new DateTimeOffset(2026, 12, 23, 9, 31, 0, TimeSpan.Zero) });
    });

    [TestMethod]
    public Task TimeZone_IsUsedAtOnce() => RunAsync(async () =>
    {
        _system.Send(Samples.Zone.Id);
        await ExpectAsync(static state => state with { Zone = Samples.Zone });
        _system.Send("Nowhere/Town");
        await ExpectAsync(static state => state with { Zone = TimeZoneInfo.Utc });
    });

    [TestMethod]
    [DataRow("melody.demo")]
    [DataRow("melody.settings-page")]
    public Task Button_StartsItsAppWithThePointer(string app) => RunAsync(async () =>
    {
        DashboardButton chosen = DashboardButton.All.Single(button => button.App == app);
        Rectangle button = DashboardView.GetPlace(chosen, Samples.Width, Samples.Height);
        _display.Surface!.Send(Button(isDown: true)); // The pointer is not there.
        _display.Surface!.Send(Button(isDown: false));
        _display.Surface!.Send(new SurfaceEvent(Pointer: new PointerEvent(button.X + 0.5, button.Y + 0.5)));
        await ExpectAsync(state => state with { Hovered = chosen });
        await _display.WaitForAsync(() => _display.Surface!.Cursors is ["Hand"]);
        Assert.AreEqual(0, _services.StartCount);

        _display.Surface!.Send(Button(isDown: true));
        Assert.AreEqual(app, await _services.Started.Task.WaitAsync(s_timeout));
        await ExpectAsync(state => state with { Starting = chosen });
        _services.StartResult.SetResult();
        await ExpectAsync(state => state with { Starting = null });

        _display.Surface!.Send(new SurfaceEvent(HasFocus: true));
        _display.Surface!.Send(new SurfaceEvent(HasFocus: false)); // The app is in front.
        await ExpectAsync(state => state with { Hovered = null });
        await _display.WaitForAsync(() => _display.Surface!.Cursors is ["Hand", "Arrow"]);
        Assert.AreEqual(1, _services.StartCount);
    });

    [TestMethod]
    public Task Enter_StartsTheDemoOnce_AndShowsWhyItFailed() => RunAsync(async () =>
    {
        _display.Surface!.Send(s_enter);
        await ExpectAsync(state => state with { Starting = DashboardButton.Demo });
        _display.Surface!.Send(Key(KeyNames.Enter, isDown: false));
        _display.Surface!.Send(s_enter);
        Rectangle button = DashboardView.GetPlace(DashboardButton.Settings, Samples.Width, Samples.Height);
        _display.Surface!.Send(new SurfaceEvent(Pointer: new PointerEvent(button.X + 0.5, button.Y + 0.5)));
        // A disabled button has no hover color. Only the cursor proves the app has read the second key.
        await _display.WaitForAsync(() => _display.Surface!.Cursors.LastOrDefault() is "Hand");
        await ExpectAsync(state => state with { Hovered = DashboardButton.Settings });
        _services.StartResult.SetException(new JsonRpcException(ServicesErrorCodes.StartFailed, "The demo has no driver."));
        await ExpectAsync(state => state with { Starting = null, StartFault = "The demo has no driver." });
        Assert.AreEqual(1, _services.StartCount);
    });

    [TestMethod]
    public Task KeyS_OpensTheSettings_AndTellsHowToFindThemWhenTheyRun() => RunAsync(async () =>
    {
        ServiceStatus page = Samples.Service("melody.settings-page");
        _services.Send(page);
        await ExpectAsync(state => state with { Services = [page] });
        _display.Surface!.Send(new SurfaceEvent(Key: new KeyEvent("S", 31, IsDown: true, IsRepeat: false, KeyModifiers.None, "s")));
        Assert.AreEqual("melody.settings-page", await _services.Started.Task.WaitAsync(s_timeout));
        await ExpectAsync(state => state with { Starting = DashboardButton.Settings });
        _services.StartResult.SetResult();
        await ExpectAsync(state => state with { Starting = null, StartFault = "This app runs already. Alt+Tab brings it to the front." });
        _display.Surface!.Send(new SurfaceEvent(HasFocus: true));
        _display.Surface!.Send(new SurfaceEvent(HasFocus: false));
        await ExpectAsync(state => state with { StartFault = null });
    });

    [TestMethod]
    public Task Resize_DropsTheButtonAtTheOldPosition() => RunAsync(async () =>
    {
        Rectangle button = DashboardView.GetPlace(DashboardButton.Settings, Samples.Width, Samples.Height);
        _display.Surface!.Send(new SurfaceEvent(Pointer: new PointerEvent(button.X + 1, button.Y + 1)));
        await ExpectAsync(state => state with { Hovered = DashboardButton.Settings });
        _display.Size = new SurfaceSize(1024, 400);
        _display.Surface.Send(Button(isDown: true));
        Rectangle next = DashboardView.GetPlace(DashboardButton.Demo, 1024, 400);
        _display.Surface.Send(new SurfaceEvent(Pointer: new PointerEvent(next.X + 1, next.Y + 1)));
        await ExpectAsync(state => state with { Hovered = DashboardButton.Demo });
        Assert.AreEqual(0, _services.StartCount);
    });

    [TestMethod]
    public Task AnotherSize_AndAnotherDisplay_ShowTheSame() => RunAsync(async () =>
    {
        _services.Send(Samples.Service("melody.log"));
        await ExpectAsync(state => state with { Services = [Samples.Service("melody.log")] });
        _display.Size = new SurfaceSize(1024, 400);
        await ExpectAsync(static state => state);
        await _display.RestartAsync();
        await ExpectAsync(static state => state);
    });

    [TestMethod]
    public async Task Close_EndsTheApp()
    {
        // This machine has no door for a PC, as a release.
        await using TestMachine machine = await TestMachine.StartAsync(_display, _services, _log, _network, _time, _system);
        await using MelodyClient melody = await machine.ConnectAppAsync();
        _display.IsAutomatic = false;
        Task app = DashboardApp.RunAsync(melody, _clock);

        // Another app is in front, so the drawing waits for a free image. The end must not wait with it.
        for (int i = 1; i <= 3; i++)
        {
            await _display.WaitForAsync(() => _display.Surface?.Presented.Count >= i);
            _services.Send(Samples.Service("melody.log", restarts: i));
        }
        _display.Surface!.Send(new SurfaceEvent(CloseRequested: true));
        await app.WaitAsync(s_timeout);
        await _display.WaitForAsync(() => _display.OpenCount == 0);
        Assert.AreEqual("", _display.Faults);
    }

    private static SurfaceEvent Key(string name, bool isDown = true) => new(Key: new KeyEvent(name, 28, isDown, IsRepeat: false, KeyModifiers.None, null));

    private static SurfaceEvent Button(bool isDown) => new(Button: new ButtonEvent(PointerButton.Left, isDown));

    /// <summary>Runs the app until the end of the test. System then stops it.</summary>
    private async Task RunAsync(Func<Task> test)
    {
        await using TestMachine machine = await TestMachine.StartAsync(_display, _services, _log, _network, _time, _system, _devlink);
        await using MelodyClient melody = await machine.ConnectAppAsync();
        Task app = DashboardApp.RunAsync(melody, _clock);
        await ExpectAsync(static state => state);
        Task done = test();
        if (await Task.WhenAny(app, done) == app) await app;
        await done;
        await machine.StopAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => app.WaitAsync(s_timeout));
        Assert.IsTrue(melody.Stopping.IsCancellationRequested);
        await _display.WaitForAsync(() => _display.OpenCount == 0);
        Assert.AreEqual("", _display.Faults);
    }

    /// <summary>Waits until the app waits for a time of this length. Only then the test can move the clock.</summary>
    private async Task WaitForWaitAsync(TimeSpan time)
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        while (!_clock.IsWaiting(time)) await Task.Delay(5, timeout.Token);
    }

    /// <summary>Waits until the screen has the picture of a state, which is the last one with a change.</summary>
    private async Task ExpectAsync(Func<DashboardState, DashboardState> change)
    {
        _expected = change(_expected);
        SurfaceSize size = _display.Size;
        uint[] pixels = Samples.Draw(_expected, size.Width, size.Height);
        await _display.WaitForAsync(() => _display.Surface?.Shown is { } shown && shown.Pixels.AsSpan().SequenceEqual(pixels), $"the picture of {_expected}");
    }
}
