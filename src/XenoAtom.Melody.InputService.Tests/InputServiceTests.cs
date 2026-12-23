// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Tests;
using XenoAtom.Melody.TimeService.Tests;
using static XenoAtom.Melody.InputService.Tests.Waiting;
using InputEvent = XenoAtom.Melody.Contracts.InputEvent;

namespace XenoAtom.Melody.InputService.Tests;

/// <summary>The service with its loop and its clients, on a machine without a kernel.</summary>
[TestClass]
[DoNotParallelize] // The files of the devices are one hook for the process.
public sealed class InputServiceTests
{
    private readonly FakeMachine _fake = new();
    private readonly TestLog _log = new();

    [TestCleanup]
    public void Cleanup()
    {
        _log.Dispose();
        _fake.Dispose();
    }

    [TestMethod]
    public async Task Devices_AreTakenAndRead_AlsoThoseThatComeLater()
    {
        FakeInputFile keyboard = FakeInputFile.Keyboard(), mouse = FakeInputFile.Mouse(), other = new();
        _fake.Plug("input/event0", keyboard);
        _fake.Plug("input/mouse0", mouse);
        _fake.Plug("input/event1", other);
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        CollectionAssert.AreEqual(new[] { new InputDevice(1, "Device 1", "input/event0", "keyboard") }, await WaitForDevicesAsync(input, 1));
        Assert.IsTrue(keyboard.IsTaken);
        Assert.IsTrue(other.IsDisposed);
        Assert.IsFalse(other.IsTaken);

        await using EventReader reader = await EventReader.OpenAsync(input);
        _fake.Plug("input/event2", mouse);
        CollectionAssert.AreEqual(new[] { 1, 2 }, (await WaitForDevicesAsync(input, 2)).Select(static device => device.Id).ToArray());
        keyboard.Press(Codes.KeyA);
        Assert.AreEqual(new InputEvent(1, Key: new KeyEvent("A", 30, true, false, KeyModifiers.None, "a")), await reader.NextAsync());
        Assert.IsFalse((await reader.NextAsync()).Key!.IsDown);
        mouse.Send((EvdevEventType.Rel, Codes.RelX, 7));
        Assert.AreEqual(new InputEvent(2, Moved: new PointerMovement(7, 0)), await reader.NextAsync());

        // A device of no use is opened only once.
        Assert.HasCount(1, _fake.Opened.Where(static file => file == "input/event1").ToArray());
        CollectionAssert.DoesNotContain(_fake.Opened, "input/mouse0");
    }

    [TestMethod]
    public async Task Unplugged_ReleasesItsKeys_AndItsFileCanBeUsedAgain()
    {
        FakeInputFile keyboard = FakeInputFile.Keyboard();
        DeviceEntry first = _fake.Plug("input/event0", keyboard);
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await WaitForDevicesAsync(input, 1);
        await using EventReader reader = await EventReader.OpenAsync(input);
        keyboard.Key(Codes.KeyLeftCtrl, 1);
        keyboard.Key(Codes.KeyA, 1);
        await reader.NextAsync(2);

        // The next device already has the file when the service learns that the first one is gone.
        FakeInputFile next = FakeInputFile.Keyboard();
        _fake.SetFile("input/event0", LinuxResult<IInputFile>.Success(next));
        _fake.Devices.Set(first with { Path = "/devices/next" });
        keyboard.Unplug();
        InputEvent[] events = await reader.NextAsync(2);
        CollectionAssert.AreEqual(new[] { (1, "A", false), (1, "LeftCtrl", false) }, events.Select(static e => (e.Device, e.Key!.Key, e.Key.IsDown)).ToArray());
        await WaitUntilAsync(() => next.IsTaken);
        Assert.IsTrue(keyboard.IsDisposed);

        next.Press(Codes.KeyA);
        Assert.AreEqual((2, "a"), ((await reader.NextAsync()) is var e ? (e.Device, e.Key!.Text) : default));
        Assert.AreEqual(2, (await input.ListDevicesAsync()).Single().Id);
    }

    [TestMethod]
    public async Task Unplugged_IsNotOpenedAgain_WhileTheOldStateIsStillThere()
    {
        FakeInputFile keyboard = FakeInputFile.Keyboard();
        DeviceEntry entry = _fake.Plug("input/event0", keyboard);
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await WaitForDevicesAsync(input, 1);
        keyboard.Unplug();
        await WaitForDevicesAsync(input, 0);
        _fake.Plug("input/event1", FakeInputFile.Mouse());
        await WaitForDevicesAsync(input, 1);
        CollectionAssert.AreEqual(new[] { "input/event0", "input/event1" }, _fake.Opened.ToArray());
        Assert.AreEqual(entry, _fake.Devices.State[0]);
        AssertNoWarning();
    }

    [TestMethod]
    public async Task Device_ThatCannotBeUsed_IsOneWarning_AndTriedAgain()
    {
        FakeInputFile taken = FakeInputFile.Keyboard();
        taken.TakeResult = LinuxError.NoSuchDevice;
        _fake.Plug("input/event0", taken);
        taken = FakeInputFile.Keyboard();
        taken.TakeResult = LinuxError.Busy;
        _fake.Plug("input/event1", taken);
        _fake.Plug("input/event2", LinuxError.PermissionDenied);
        _fake.Plug("input/event3", FakeInputFile.Mouse());
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        Assert.AreEqual("input/event3", (await WaitForDevicesAsync(input, 1)).Single().File);
        Assert.IsTrue(taken.IsDisposed);

        FakeInputFile free = FakeInputFile.Keyboard();
        _fake.SetFile("input/event1", LinuxResult<IInputFile>.Success(free));
        _fake.Plug("input/event4", FakeInputFile.Mouse());
        await WaitForDevicesAsync(input, 3);
        Assert.IsTrue(free.IsTaken);
        string[] warnings = [.. _log.Entries.Where(static entry => entry.Level >= LogLevel.Warn).Select(static entry => entry.Message)];
        Assert.HasCount(2, warnings, string.Join("\n", warnings));
        Assert.Contains("(input/event1)", warnings[0]);
        Assert.Contains("(input/event2)", warnings[1]);
    }

    [TestMethod]
    public async Task DevicesService_ThatFails_IsAskedAgain_AndTheDevicesStayOpen()
    {
        var time = new FakeTimeProvider();
        var clock = new ServiceClock(time);
        FakeInputFile keyboard = FakeInputFile.Keyboard();
        _fake.Plug("input/event0", keyboard);
        await using TestMachine machine = await _fake.StartAsync(clock);
        IInput input = machine.Open<IInput>();
        await WaitForDevicesAsync(input, 1);
        await using EventReader reader = await EventReader.OpenAsync(input);

        // Its next instance does not know all devices yet.
        DeviceEntry[] state = _fake.Devices.State;
        _fake.Devices.Set();
        _fake.Devices.Fail("no devices");
        await WaitUntilAsync(() => _log.Entries.Any(static entry => entry.Message.Contains("no devices", StringComparison.Ordinal)));
        keyboard.Press(Codes.KeyA);
        await reader.NextAsync(2);
        await WaitUntilAsync(() => clock.IsWaiting(InputDevices.FirstDelay));
        time.Advance(InputDevices.FirstDelay);
        await WaitUntilAsync(() => _fake.Devices.Watches == 2);
        _fake.Devices.Set(state);
        _fake.Plug("input/event1", FakeInputFile.Mouse());
        CollectionAssert.AreEqual(new[] { 1, 2 }, (await WaitForDevicesAsync(input, 2)).Select(static device => device.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "input/event0", "input/event1" }, _fake.Opened.ToArray());
    }

    [TestMethod]
    public async Task Lights_FollowTheLocks_OnAllKeyboards()
    {
        FakeInputFile one = FakeInputFile.Keyboard(), two = FakeInputFile.Keyboard();
        one.Lights = KeyModifiers.NumLock;
        two.Lights = KeyModifiers.CapsLock;
        _fake.Plug("input/event0", one);
        _fake.Plug("input/event1", two);
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await WaitForDevicesAsync(input, 2);
        Assert.AreEqual(KeyModifiers.NumLock, two.Lights, "The first keyboard decides.");

        await using EventReader reader = await EventReader.OpenAsync(input);
        two.Press(Codes.KeyCapsLock);
        Assert.AreEqual(KeyModifiers.NumLock | KeyModifiers.CapsLock, (await reader.NextAsync()).Key!.Modifiers);
        Assert.AreEqual(KeyModifiers.NumLock | KeyModifiers.CapsLock, one.Lights);
        await input.PressKeysAsync("NumLock");
        Assert.AreEqual(KeyModifiers.CapsLock, one.Lights);
        Assert.AreEqual(KeyModifiers.CapsLock, two.Lights);

        // The next process reads them from the lights, and the state of the devices is not lost.
        await machine.RestartAsync();
        var third = FakeInputFile.Keyboard();
        _fake.Plug("input/event2", third);
        await WaitForDevicesAsync(input, 3);
        Assert.AreEqual(KeyModifiers.CapsLock, third.Lights);
    }

    [TestMethod]
    public async Task PowerButton_SwitchesOffOnce_AndTheNextPressTriesAgainAfterAFailure()
    {
        FakeInputFile button = new(keys: [Codes.KeyPower]);
        _fake.Plug("input/event0", button);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _fake.Services.OnPowerOff = () => answer.Task;
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        Assert.AreEqual("buttons", (await WaitForDevicesAsync(input, 1)).Single().Kind);

        // Nobody reads the events.
        button.Key(Codes.KeyPower, 1);
        await WaitUntilAsync(() => _fake.Services.PowerOffs == 1);
        button.Key(Codes.KeyPower, 0);
        button.Press(Codes.KeyPower);
        await WaitUntilAsync(() => button.IsRead);
        await input.ListDevicesAsync();
        Assert.AreEqual(1, _fake.Services.PowerOffs);

        _fake.Services.OnPowerOff = static () => Task.CompletedTask;
        answer.SetException(new JsonRpcException(JsonRpcErrorCodes.WrongState, "not now"));
        await WaitUntilAsync(() => _log.Entries.Any(static entry => entry.Message.Contains("not now", StringComparison.Ordinal)));
        button.Press(Codes.KeyPower);
        await WaitUntilAsync(() => _fake.Services.PowerOffs == 2);
        button.Press(Codes.KeyPower);
        await WaitUntilAsync(() => button.IsRead);
        await input.ListDevicesAsync();
        Assert.AreEqual(2, _fake.Services.PowerOffs);
    }

    [TestMethod]
    public async Task CtrlAltDel_RestartsTheMachineOnce()
    {
        FakeInputFile keyboard = FakeInputFile.Keyboard();
        _fake.Plug("input/event0", keyboard);
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await WaitForDevicesAsync(input, 1);
        keyboard.Key(Codes.KeyLeftCtrl, 1);
        keyboard.Key(Codes.KeyLeftAlt, 1);
        keyboard.Press(Codes.KeyDelete);
        await WaitUntilAsync(() => _fake.Services.Restarts == 1);

        // A PC has the same keys, and the machine ends already.
        await input.PressKeysAsync("Ctrl+Alt+Delete");
        Assert.AreEqual((1, 0), (_fake.Services.Restarts, _fake.Services.PowerOffs));
    }

    [TestMethod]
    public async Task TypeText_TypesEachCharacter_WhateverSomebodyHolds()
    {
        const string Text = "Hello, World!\n\tC:\\temp \"~`{}[]<>?/|_-+=";
        FakeInputFile keyboard = FakeInputFile.Keyboard();
        _fake.Plug("input/event0", keyboard);
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await WaitForDevicesAsync(input, 1);
        await using EventReader reader = await EventReader.OpenAsync(input);
        await input.TypeTextAsync(Text);
        Assert.AreEqual(Text, await reader.ReadTextAsync(Text.Length));

        keyboard.Key(Codes.KeyLeftCtrl, 1);
        keyboard.Press(Codes.KeyCapsLock);
        await reader.NextAsync(3);
        await input.TypeTextAsync(Text);
        Assert.AreEqual(Text, await reader.ReadTextAsync(Text.Length));
    }

    [TestMethod]
    public async Task TypeText_OfTheGreatestLength_NeverEndsAStream()
    {
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await using EventReader reader = await EventReader.OpenAsync(input);
        string one = new('A', InputService.MaxTextLength), two = new('b', InputService.MaxTextLength);
        Task first = input.TypeTextAsync(one), second = input.TypeTextAsync(two);
        Assert.AreEqual(one + two, await reader.ReadTextAsync(one.Length + two.Length), "One text after the other.");
        await first;
        await second;
    }

    [TestMethod]
    public async Task TypeText_ThatIsCancelled_LeavesNoKeyDown_AndTheNextOneWorks()
    {
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await using EventReader reader = await EventReader.OpenAsync(input);
        using var cancellation = new CancellationTokenSource();

        // The reader reads nothing, so the call has to wait.
        Task typing = input.TypeTextAsync(new string('A', InputService.MaxTextLength), cancellation.Token);
        await reader.NextAsync();
        Assert.IsFalse(typing.IsCompleted);
        await cancellation.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => typing);
        Task next = input.PressKeysAsync("Escape");

        var down = new HashSet<string> { "LeftShift" };
        while (await reader.NextAsync() is { Key: { } key } && (key.Key != "Escape" || key.IsDown))
        {
            if (key.IsDown) Assert.IsTrue(down.Add(key.Key));
            else Assert.IsTrue(down.Remove(key.Key));
            if (key.Key == "Escape") Assert.HasCount(1, down);
        }

        await next;
    }

    [TestMethod]
    public async Task Calls_WithSomethingWrong_AreRefused_BeforeAnythingHappens()
    {
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await using EventReader reader = await EventReader.OpenAsync(input);
        Assert.Contains("'é' U+00E9", await RefusedAsync(() => input.TypeTextAsync("café")));
        Assert.Contains("'😀' U+1F600", await RefusedAsync(() => input.TypeTextAsync("a😀")));
        Assert.Contains("U+000D", await RefusedAsync(() => input.TypeTextAsync("a\r\n")));
        await RefusedAsync(() => input.TypeTextAsync(new string('a', InputService.MaxTextLength + 1)));

        Assert.Contains("Key 2 of 3", await RefusedAsync(() => input.PressKeysAsync("Ctrl+Secret+T")));
        foreach (string keys in new[] { "", "+", "Ctrl+", "Power", "Ctrl T", new string('A', 200) }) Assert.DoesNotContain("Power", await RefusedAsync(() => input.PressKeysAsync(keys)));

        await RefusedAsync(() => input.MovePointerAsync(1.01, 0));
        await RefusedAsync(() => input.MovePointerAsync(0, -0.01));
        await RefusedAsync(() => input.ScrollAsync(0, 1e9));

        // The first event is the one of the first call that was right.
        await input.MovePointerAsync(0.25, 1);
        Assert.AreEqual(new InputEvent(0, Pointer: new PointerEvent(0.25, 1)), await reader.NextAsync());

        static async Task<string> RefusedAsync(Func<Task> call)
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(call);
            Assert.AreEqual(JsonRpcErrorCodes.InvalidParams, exception.Code, exception.Message);
            return exception.Message;
        }
    }

    [TestMethod]
    public async Task PressKeys_PressesThemTogether()
    {
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await using EventReader reader = await EventReader.OpenAsync(input);
        await input.PressKeysAsync("Ctrl + Shift+T+Ctrl");
        CollectionAssert.AreEqual(new KeyEvent[]
        {
            new("LeftCtrl", 29, true, false, KeyModifiers.None, null),
            new("LeftShift", 42, true, false, KeyModifiers.Ctrl, null),
            new("T", 20, true, false, KeyModifiers.Ctrl | KeyModifiers.Shift, null),
            new("T", 20, false, false, KeyModifiers.Ctrl | KeyModifiers.Shift, null),
            new("LeftShift", 42, false, false, KeyModifiers.Ctrl, null),
            new("LeftCtrl", 29, false, false, KeyModifiers.None, null),
        }, (await reader.NextAsync(6)).Select(static e => e.Key).ToArray());
    }

    /// <summary>What the PC holds changes its other calls, and only its own release ends it.</summary>
    [TestMethod]
    public async Task SetKeys_HoldsThem_UntilTheyAreReleased()
    {
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await using EventReader reader = await EventReader.OpenAsync(input);
        await input.SetKeysAsync("Shift+Ctrl", isDown: true);
        await input.PressKeysAsync("Ctrl+T");
        await input.SetKeysAsync("Ctrl", isDown: false);
        await input.TypeTextAsync("a");
        await input.SetKeysAsync("Shift", isDown: false);
        await input.SetKeysAsync("Shift", isDown: false); // It is up already.
        await input.TypeTextAsync("a");
        CollectionAssert.AreEqual(
            new (string, bool, string?)[] { ("LeftShift", true, null), ("LeftCtrl", true, null), ("T", true, null), ("T", false, null), ("LeftCtrl", false, null), ("A", true, "A"), ("A", false, null), ("LeftShift", false, null), ("A", true, "a"), ("A", false, null) },
            (await reader.NextAsync(10)).Select(static e => (e.Key!.Key, e.Key.IsDown, e.Key.Text)).ToArray());
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => input.SetKeysAsync("Secret", isDown: true));
    }

    [TestMethod]
    public async Task Pointer_IsMovedClickedAndScrolledByThePC()
    {
        await using TestMachine machine = await _fake.StartAsync();
        IInput input = machine.Open<IInput>();
        await using EventReader reader = await EventReader.OpenAsync(input);
        await input.MovePointerAsync(0, 0.5);
        await input.ClickAsync(PointerButton.Right);
        await input.ScrollAsync(-1, 2.5);
        CollectionAssert.AreEqual(new InputEvent[]
        {
            new(0, Pointer: new PointerEvent(0, 0.5)),
            new(0, Button: new ButtonEvent(PointerButton.Right, true)),
            new(0, Button: new ButtonEvent(PointerButton.Right, false)),
            new(0, Scroll: new ScrollEvent(-1, 2.5)),
        }, await reader.NextAsync(4));
    }

    [TestMethod]
    public async Task Permissions_AreNeeded()
    {
        await using TestMachine machine = await _fake.StartAsync();
        IInput visitor = machine.Open<IInput>(permissions: []);
        await visitor.ListDevicesAsync();
        await using IAsyncEnumerator<InputEvent> events = visitor.ReadEventsAsync().GetAsyncEnumerator();
        Assert.AreEqual("melody.input/read", (await Assert.ThrowsExactlyAsync<JsonRpcException>(async () => await events.MoveNextAsync())).Permission);
        foreach (Func<Task> call in new Func<Task>[] { () => visitor.TypeTextAsync("a"), () => visitor.PressKeysAsync("A"), () => visitor.MovePointerAsync(0, 0), () => visitor.ClickAsync(PointerButton.Left), () => visitor.ScrollAsync(0, 1) })
            Assert.AreEqual("melody.input/inject", (await Assert.ThrowsExactlyAsync<JsonRpcException>(call)).Permission);
    }

    [TestMethod]
    public async Task WhatIsTyped_IsInNoMessage()
    {
        var output = new ConcurrentQueue<string>();
        FakeInputFile keyboard = FakeInputFile.Keyboard();
        _fake.Plug("input/event0", keyboard);
        await using (TestMachine machine = await _fake.StartAsync(output: output.Enqueue))
        {
            SystemLog.SetLevel("", LogLevel.All);
            IInput input = machine.Open<IInput>();
            await WaitForDevicesAsync(input, 1);
            await using EventReader reader = await EventReader.OpenAsync(input);
            foreach (int code in new[] { Codes.KeyCapsLock, 59, 45, Codes.KeyPower }) keyboard.Press(code);
            await reader.NextAsync(8);
            keyboard.Lose((EvdevEventType.Key, 45, 1));
            await reader.NextAsync();
            await input.TypeTextAsync("xyzzy");
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => input.TypeTextAsync("xyzzyé"));
            await Assert.ThrowsExactlyAsync<JsonRpcException>(() => input.PressKeysAsync("Ctrl+Xyzzy"));
            keyboard.Unplug();
            await WaitForDevicesAsync(input, 0);
        }

        string[] messages = [.. _log.Entries.Select(static entry => entry.Message).Concat(output).Where(static message => !IsAboutSlowPC(message))];
        Assert.IsNotEmpty(messages);
        foreach (string message in messages)
        {
            foreach (string secret in new[] { "xyzzy", "é", "CapsLock", "F1", "45", "58", "59", "116", "KeyEvent", "Key " }) Assert.DoesNotContain(secret, message, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void AssertNoWarning()
    {
        foreach (TestLogEntry entry in _log.Entries) Assert.IsTrue(entry.Level < LogLevel.Warn || IsAboutSlowPC(entry.Message), entry.Message);
    }

    /// <summary>The loop tells for how many milliseconds a turn took, which can be any number when the PC is busy.</summary>
    private static bool IsAboutSlowPC(string message) => message.Contains("blocked the service", StringComparison.Ordinal);
}
