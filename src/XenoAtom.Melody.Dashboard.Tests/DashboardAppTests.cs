// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Drawing;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Services.Tests;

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
    private DashboardState _expected = new();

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
    public Task Button_StartsTheDemoWithThePointer() => RunAsync(async () =>
    {
        Rectangle button = DashboardView.GetButton(Samples.Width, Samples.Height);
        _display.Surface!.Send(Button(isDown: true)); // The pointer is not there.
        _display.Surface!.Send(Button(isDown: false));
        _display.Surface!.Send(new SurfaceEvent(Pointer: new PointerEvent(button.X + 0.5, button.Y + 0.5)));
        await ExpectAsync(state => state with { IsButtonHovered = true });
        Assert.AreEqual(0, _services.StartCount);

        _display.Surface!.Send(Button(isDown: true));
        Assert.AreEqual("melody.demo", await _services.Started.Task.WaitAsync(s_timeout));
        await ExpectAsync(state => state with { IsDemoStarting = true });
        _services.StartResult.SetResult();
        await ExpectAsync(state => state with { IsDemoStarting = false });

        _display.Surface!.Send(new SurfaceEvent(HasFocus: true));
        _display.Surface!.Send(new SurfaceEvent(HasFocus: false)); // The demo is in front.
        await ExpectAsync(state => state with { IsButtonHovered = false });
        Assert.AreEqual(1, _services.StartCount);
    });

    [TestMethod]
    public Task Enter_StartsTheDemoOnce_AndShowsWhyItFailed() => RunAsync(async () =>
    {
        _display.Surface!.Send(s_enter);
        await ExpectAsync(state => state with { IsDemoStarting = true });
        _display.Surface!.Send(Key(KeyNames.Enter, isDown: false));
        _display.Surface!.Send(s_enter);
        _services.StartResult.SetException(new JsonRpcException(ServicesErrorCodes.StartFailed, "The demo has no driver."));
        await ExpectAsync(state => state with { IsDemoStarting = false, DemoFault = "The demo has no driver." });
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
        await using TestMachine machine = await TestMachine.StartAsync(_display, _services, _log);
        await using MelodyClient melody = await machine.ConnectAppAsync();
        _display.IsAutomatic = false;
        Task app = DashboardApp.RunAsync(melody);

        // Another app is in front, so the drawing waits for a free image. The end must not wait with it.
        for (int i = 1; i <= 3; i++)
        {
            await _display.WaitForAsync(() => _display.Surface?.Presented.Count == i);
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
        await using TestMachine machine = await TestMachine.StartAsync(_display, _services, _log);
        await using MelodyClient melody = await machine.ConnectAppAsync();
        Task app = DashboardApp.RunAsync(melody);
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

    /// <summary>Waits until the screen has the picture of a state, which is the last one with a change.</summary>
    private async Task ExpectAsync(Func<DashboardState, DashboardState> change)
    {
        _expected = change(_expected);
        SurfaceSize size = _display.Size;
        uint[] pixels = Samples.Draw(_expected, size.Width, size.Height);
        await _display.WaitForAsync(() => _display.Surface?.Shown is { } shown && shown.Pixels.AsSpan().SequenceEqual(pixels), $"the picture of {_expected}");
    }
}
