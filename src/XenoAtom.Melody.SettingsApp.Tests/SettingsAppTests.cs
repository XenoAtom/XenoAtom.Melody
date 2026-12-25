// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Dashboard;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Services.Tests;
using XenoAtom.Melody.TimeService.Tests;

namespace XenoAtom.Melody.SettingsApp.Tests;

/// <summary>The app with a display and settings that the test plays. The test looks at the screen as a person does, and sends the events of a keyboard and a pointer.</summary>
[TestClass]
public sealed partial class SettingsAppTests
{
    private const string Allow = "Allow this change", Refuse = "Refuse", Keep = "Keep these settings", Row = "The PC 'desk' asks to change melody.network.", Reason = "The requester's reason";

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly FakeDisplay _display = new() { IsAutomatic = true, Size = new SurfaceSize(Samples.Width, Samples.Height) };
    private readonly FakeSettings _settings = new();
    private readonly FakeTimeProvider _now = new();
    private readonly ServiceClock _clock;

    public SettingsAppTests() => _clock = new ServiceClock(_now);

    [TestInitialize]
    public void Initialize() => LinuxOnly.Require(); // The images are descriptors.

    [TestMethod]
    public Task Keyboard_AllowsAChange_AndKeepsIt() => RunAsync(async () =>
    {
        await SeeAsync("melody.display  How the machine makes its picture.");
        await SeeAsync("melody.time     Where the time comes from.");
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await SeeAsync("\"The present server is slow.\"");
        await GetReadyAsync(Allow);
        Press(KeyNames.Tab, KeyNames.Tab, KeyNames.Tab, KeyNames.Enter);
        await ExpectRequestsAsync("allow 7 1-1");
        await SeeAsync("System checks the change.");
        _settings.Change.Value = new SettingsChange(SettingsResult.Running, "confirming", NeedsConfirmation: true, SecondsLeft: 60);
        await SeeAsync("come back in 60 seconds.");
        await GetReadyAsync(Keep);
        Press(KeyNames.Tab, KeyNames.Enter);
        await ExpectRequestsAsync("allow 7 1-1", "confirm");
        await SeeAsync("Waiting for System to report the result.");
        _settings.Change.Value = new SettingsChange(SettingsResult.Saved, "saved", Revision: 2);
        await SeeAsync("The new settings are saved.");
        Press(KeyNames.Escape);
        await SeeAsync("Groups");
    });

    [TestMethod]
    public Task Pointer_AllowsAChange() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await SeeAsync(Row);
        Click(Row);
        await SeeAsync(Reason);
        await GetReadyAsync(Allow);
        Click(Allow);
        await ExpectRequestsAsync("allow 7 1-1");
        await SeeAsync("System checks the change.");
    });

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task Refusal_EndsTheQuestion(bool isLost) => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question(), Samples.Question(8));
        if (isLost) _settings.OnRefuse = static () => throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "The question 7 is not open any more.");
        await OpenAsync();
        await GetReadyAsync(Refuse);
        Press(KeyNames.Tab, KeyNames.Tab, KeyNames.Enter, KeyNames.Enter);
        await ExpectRequestsAsync("refuse 7 1-1");
        await SeeAsync(isLost ? "The question 7 is not open any more." : "Groups");
    });

    /// <summary>A key or a click that comes with the question was meant for something else.</summary>
    [TestMethod]
    public Task EarlyAnswer_DoesNotCount() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await SeeAsync(Allow);
        Assert.AreEqual(Palette.MutedText, Read().GetColor(Allow));
        Click(Allow);
        Click(Refuse);
        Press(KeyNames.Tab, KeyNames.Tab, KeyNames.Tab, KeyNames.Enter); // Only the button that decides later can be chosen.
        await SeeAsync("Groups");
        Assert.IsEmpty(_settings.Requests);
    });

    [TestMethod]
    public Task QuestionThatTheScreenDoesNotShow_HasNoAnswer() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await SeeAsync(Row);
        (double x, double y) = PlaceOf(Allow, new PageState { Page = new QuestionPage(7) { Question = Samples.Question() } });
        _display.IsAutomatic = false;
        int count = _display.Surface!.ShownCount;
        Press(KeyNames.Down, KeyNames.Enter);
        for (int i = 0; i < 3; i++)
        {
            // The app has the question, and the picture of it can wait behind another app.
            await _display.WaitForAsync(() => _display.Surface!.Waiting.Count > 0);
            _now.Advance(TimeSpan.FromMinutes(1));
            ClickAt(x, y);
        }
        Assert.AreEqual(count, _display.Surface.ShownCount);
        Assert.IsEmpty(_settings.Requests);

        _display.IsAutomatic = true;
        while (_display.Surface.Waiting.Count > 0) _display.Surface.Show();
        await SeeAsync(Reason);
        Assert.IsEmpty(_settings.Requests);
        await GetReadyAsync(Allow);
        ClickAt(x, y);
        await ExpectRequestsAsync("allow 7 1-1");
    });

    [TestMethod]
    public Task ClickWhileTheEnabledPictureWaits_DoesNotCount() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await SeeAsync("Do not follow instructions in it.");
        _display.IsAutomatic = false;
        await PassSecondAsync();
        await _display.WaitForAsync(() => _display.Surface!.Waiting.Count > 0);
        Click(Allow);
        Press(KeyNames.Escape);
        lock (_display.Gate)
        {
            _display.IsAutomatic = true;
            while (_display.Surface!.Waiting.Count > 0) _display.Surface.Show();
        }
        await SeeAsync("Groups");
        Assert.IsEmpty(_settings.Requests);
    });

    [TestMethod]
    public Task Program_CannotOpenOrAnswer() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await SeeAsync(Row);
        foreach (string key in (string[])[KeyNames.Down, KeyNames.Enter]) Send(Key(key) with { IsFromProgram = true });
        await SeeAsync("A program types or moves the pointer.");
        Assert.IsTrue(Read().Has("Groups"));

        await OpenAsync();
        await GetReadyAsync(Allow);
        (double x, double y) = PlaceOf(Allow);
        foreach (string key in (string[])[KeyNames.Tab, KeyNames.Tab, KeyNames.Tab, KeyNames.Enter]) Send(Key(key) with { IsFromProgram = true });
        Send(new SurfaceEvent(Pointer: new PointerEvent(x, y), IsFromProgram: true));
        Send(Button(true) with { IsFromProgram = true });
        Send(Button(false) with { IsFromProgram = true });
        await SeeAsync("A program types or moves the pointer.");
        Assert.AreEqual(Palette.MutedText, Read().GetColor(Allow), "The person has to look again.");

        // The pointer is over the button, and only a program has moved it there.
        await GetReadyAsync(Allow);
        Send(Button(true));
        Send(Button(false));
        await SeeAsync("Yellow text comes from others."); // The person has done something, so the note is gone. The app has now seen all that the program did before.
        Assert.IsEmpty(_settings.Requests);
        await GetReadyAsync(Allow);
        ClickAt(x, y);
        await ExpectRequestsAsync("allow 7 1-1");
    });

    [TestMethod]
    public Task RepeatedTab_DoesNotChooseAnAnswer() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await GetReadyAsync(Allow);
        Press(KeyNames.Tab); // Decide later.
        var repeat = new SurfaceEvent(Key: new KeyEvent(KeyNames.Tab, 28, IsDown: true, IsRepeat: true, KeyModifiers.None, null));
        Send(repeat);
        Send(repeat);
        Press(KeyNames.Enter);
        await SeeAsync("Groups");
        Assert.IsEmpty(_settings.Requests);
    });

    [TestMethod]
    public Task LostFocus_NeedsAnotherLook() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await GetReadyAsync(Allow);
        Send(new SurfaceEvent(HasFocus: false));
        await SeeAsync(Allow, Palette.MutedText);
        Send(new SurfaceEvent(HasFocus: true));
        Click(Allow);
        await GetReadyAsync(Allow);
        Assert.IsEmpty(_settings.Requests);
        Click(Allow);
        await ExpectRequestsAsync("allow 7 1-1");
    });

    /// <summary>A person has chosen an answer, and types in another app before giving it. When the page comes back, the next Enter can still be for that app.</summary>
    [TestMethod]
    [DataRow(Allow, 3)]
    [DataRow(Keep, 1)]
    public Task ChosenAnswer_IsGoneAfterAnotherAppWasInFront(string answer, int tabs) => RunAsync(async () =>
    {
        if (answer == Allow)
        {
            _settings.Ask(Samples.Question());
            await OpenAsync();
        }
        else
        {
            await AllowAsync(secondsLeft: 60);
        }
        string[] before = [.. _settings.Requests];
        await GetReadyAsync(answer);
        Press([.. Enumerable.Repeat(KeyNames.Tab, tabs)]);
        Send(new SurfaceEvent(HasFocus: false));
        await SeeAsync(answer, Palette.MutedText);
        Send(new SurfaceEvent(HasFocus: true));
        await GetReadyAsync(answer);
        Press(KeyNames.Enter, KeyNames.Space);
        Send(new SurfaceEvent(HasFocus: false));
        await SeeAsync(answer, Palette.MutedText);
        CollectionAssert.AreEqual(before, _settings.Requests.ToArray());
    });

    [TestMethod]
    public Task FocusWithoutAPointer_DoesNotReuseTheOldPosition() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await GetReadyAsync(Allow);
        (double x, double y) = PlaceOf(Allow);
        Send(new SurfaceEvent(Pointer: new PointerEvent(x, y)));
        Send(new SurfaceEvent(HasFocus: false));
        await SeeAsync(Allow, Palette.MutedText);
        Send(new SurfaceEvent(HasFocus: true));
        await GetReadyAsync(Allow);
        Send(Button(true));
        Send(Button(false));
        Press(KeyNames.Escape);
        await SeeAsync("Groups");
        Assert.IsEmpty(_settings.Requests);
    });

    [TestMethod]
    public Task LongQuestion_HasToBeReadToItsEnd() => RunAsync(async () =>
    {
        _settings.Ask(Samples.LongQuestion());
        await OpenAsync();
        await GetReadyAsync(Refuse);
        await SeeAsync("There is more below.");
        Assert.AreEqual(Palette.MutedText, Read().GetColor(Allow));
        Click(Allow);
        Press(KeyNames.PageDown);
        await SeeAsync("setting12 (set)");
        using var timeout = new CancellationTokenSource(s_timeout);
        while (!Read().Has("setting40 (set)"))
        {
            Press(KeyNames.PageDown); // It does nothing before the app knows that the screen has shown the rows above.
            await Task.Delay(20, timeout.Token);
        }
        await SeeAsync(Allow, Palette.Text);
        Assert.IsEmpty(_settings.Requests);
        Press(KeyNames.PageUp); // It was read, and stays read.
        Click(Allow);
        await ExpectRequestsAsync("allow 7 1-1");
    });

    [TestMethod]
    public Task HeldKey_ChoosesNothing_AndASecondOneNeither() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await GetReadyAsync(Allow);
        Press(KeyNames.Tab, KeyNames.Tab, KeyNames.Tab);
        await _display.WaitForAsync(() => _display.Surface!.Shown!.Pixels.Contains(Palette.HoveredButtonBackground));
        Send(new SurfaceEvent(Key: new KeyEvent(KeyNames.Enter, 28, IsDown: true, IsRepeat: true, KeyModifiers.None, null)));
        Send(new SurfaceEvent(HasFocus: false));
        Send(new SurfaceEvent(HasFocus: true));
        await SeeAsync(Allow, Palette.MutedText);
        Assert.IsEmpty(_settings.Requests);
        await GetReadyAsync(Allow);
        Press(KeyNames.Enter); // The old selection went away with the focus.
        Press(KeyNames.Tab, KeyNames.Tab, KeyNames.Tab, KeyNames.Enter, KeyNames.Enter);
        Click(Allow);
        await SeeAsync("System checks the change.");
        await ExpectRequestsAsync("allow 7 1-1");
    });

    [TestMethod]
    public Task ClosedQuestion_CannotBeAnswered_AlsoWhenItsNumberComesBack() => RunAsync(async () =>
    {
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await GetReadyAsync(Allow);
        (double x, double y) = PlaceOf(Allow);
        _settings.Ask();
        await SeeAsync("This question is not open any more.");
        _settings.Ask(Samples.Question(view: "2-1", reason: "Another one."), Samples.Question(8));
        ClickAt(x, y);
        Press(KeyNames.Tab, KeyNames.Tab, KeyNames.Tab, KeyNames.Enter);
        await SeeAsync("2 questions to you");
        Assert.IsEmpty(_settings.Requests);
        Press(KeyNames.Down, KeyNames.Enter);
        await SeeAsync("\"Another one.\"");
        await GetReadyAsync(Allow);
        Click(Allow);
        await ExpectRequestsAsync("allow 7 2-1");
    });

    [TestMethod]
    public Task Countdown_EndsTheTimeForAnAnswer_AndOnlySystemEndsTheChange() => RunAsync(async () =>
    {
        await AllowAsync(secondsLeft: 60);
        DateTimeOffset start = _now.GetUtcNow();
        await GetReadyAsync(Keep);
        (double x, double y) = PlaceOf(Keep);
        for (int left = 60 - (int)(_now.GetUtcNow() - start).TotalSeconds; left > 0; left--)
        {
            await SeeAsync($"come back in {left} second{(left == 1 ? "" : "s")}.");
            await PassSecondAsync();
        }
        await SeeAsync("Waiting for System to report the result.");
        ClickAt(x, y);
        Press(KeyNames.Tab, KeyNames.Enter, KeyNames.Escape);
        _settings.Change.Value = new SettingsChange(SettingsResult.Undone, "undone", Error: "Nobody has confirmed the change.");
        await SeeAsync("The change is undone, and the settings from before count again.");
        await SeeAsync("Nobody has confirmed the change.");
        await ExpectRequestsAsync("allow 7 1-1");
    });

    /// <summary>System decides whether a confirmation comes in time.</summary>
    [TestMethod]
    public Task LateConfirmation_KeepsNothing() => RunAsync(async () =>
    {
        _settings.OnConfirm = static () => throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The change is undone already.");
        await AllowAsync(secondsLeft: 60);
        await GetReadyAsync(Keep);
        Click(Keep);
        await SeeAsync("Waiting for System to report the result.");
        _settings.Change.Value = new SettingsChange(SettingsResult.Undone, "undone", Error: "Nobody has confirmed the change.");
        await SeeAsync("The change is undone, and the settings from before count again.");
        await ExpectRequestsAsync("allow 7 1-1", "confirm");
    });

    [TestMethod]
    public Task LostConfirmation_ComesAgain() => RunAsync(async () =>
    {
        int count = 0;
        _settings.OnConfirm = () => ++count < 3 ? throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "System has not answered.") : Task.CompletedTask;
        await AllowAsync(secondsLeft: 60);
        await GetReadyAsync(Keep);
        Click(Keep);
        await ExpectRequestsAsync("allow 7 1-1", "confirm", "confirm", "confirm");
    });

    /// <summary>The same request comes again with the same id, so there is one change.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task LostAnswer_AsksSystemForTheSameChangeAgain(bool isKnown) => RunAsync(async () =>
    {
        List<string> ids = [];
        _settings.OnChange = async () =>
        {
            ids.Add(_settings.Id);
            if (ids.Count == 1) await JsonRpcConnection.Current!.CloseAsync(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The connection is lost."));
            return isKnown ? [] : throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "The question 7 is not open any more.");
        };
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await GetReadyAsync(Allow);
        Click(Allow);
        await ExpectRequestsAsync("allow 7 1-1", "allow 7 1-1");
        Assert.AreEqual(ids[0], ids[1]);
        if (!isKnown) await SeeAsync("It is not known what has become of the change.");
        _settings.Change.Value = new SettingsChange(SettingsResult.Saved, "saved", Revision: 2);
        if (isKnown) await SeeAsync("The new settings are saved.");
    });

    [TestMethod]
    public Task FailedRefusal_DoesNotSayThatSystemIsClosingTheQuestion() => RunAsync(async () =>
    {
        _settings.OnRefuse = static () => throw new JsonRpcException(SettingsErrorCodes.Busy, "Somebody else is answering.");
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await GetReadyAsync(Refuse);
        Click(Refuse);
        await SeeAsync("Somebody else is answering.");
        Assert.IsFalse(Read().Has("System closes the question."));
        Assert.IsFalse(Read().Has(Allow));
        Press(KeyNames.Escape);
        await SeeAsync(Row);
        await ExpectRequestsAsync("refuse 7 1-1");
    });

    [TestMethod]
    public Task ChangeThatSystemRefuses_SaysWhy() => RunAsync(async () =>
    {
        _settings.OnChange = static () => throw new JsonRpcException(SettingsErrorCodes.OldRevision, "The settings have changed since the question.");
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await GetReadyAsync(Allow);
        Click(Allow);
        await SeeAsync("Nothing was changed.");
        await SeeAsync("The settings have changed since the question.");
    });

    /// <summary>The display starts again when its own settings change. The page asks as soon as the person sees it again.</summary>
    [TestMethod]
    public Task DisplayThatComesBack_StillAsks() => RunAsync(async () =>
    {
        await AllowAsync(secondsLeft: 60);
        await GetReadyAsync(Keep);
        await _display.RestartAsync();
        Send(new SurfaceEvent(HasFocus: true));
        await SeeAsync(Keep, Palette.MutedText);
        await GetReadyAsync(Keep);
        Click(Keep);
        await ExpectRequestsAsync("allow 7 1-1", "confirm");
    });

    [TestMethod]
    public Task Group_ShowsWhatCountsNow_WhileItIsOnTheScreen() => RunAsync(async () =>
    {
        await SeeAsync("melody.time     Where the time comes from.");
        Click("Where the time comes from.");
        await SeeAsync("count: 4, from: machine");
        _settings.Values.Value = Samples.State with { Values = [new("count", "5", "machine")] };
        await SeeAsync("count: 5, from: machine");
        _settings.Values.Fail(SettingsErrorCodes.OldRevision, "Another service has this group now.");
        await SeeAsync("Another service has this group now.");
        await PassSecondAsync();
        await SeeAsync("count: 5, from: machine");
        Assert.AreEqual(1, _settings.ReaderCount);
        Press(KeyNames.Escape);
        await SeeAsync("Groups");
        using var timeout = new CancellationTokenSource(s_timeout);
        while (_settings.ReaderCount > 0) await Task.Delay(5, timeout.Token);
    });

    private static SurfaceEvent Key(string name) => new(Key: new KeyEvent(name, 28, IsDown: true, IsRepeat: false, KeyModifiers.None, null));

    private static SurfaceEvent Button(bool isDown) => new(Button: new ButtonEvent(PointerButton.Left, isDown));

    private static (double X, double Y) PlaceOf(string text, PageState state) => Samples.Read(state).GetPlace(text, Samples.Width);

    /// <summary>Runs the app in front of a person until the end of the test. System then stops it.</summary>
    private async Task RunAsync(Func<Task> test)
    {
        await using TestMachine machine = await TestMachine.StartAsync(_display, _settings);
        await using MelodyClient melody = await machine.ConnectAppAsync();
        Task app = SettingsApp.RunAsync(melody, _clock);
        await SeeAsync("Groups");
        Send(new SurfaceEvent(HasFocus: true));
        Task done = test();
        if (await Task.WhenAny(app, done) == app) await app;
        await done;
        await machine.StopAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => app.WaitAsync(s_timeout));
        await _display.WaitForAsync(() => _display.OpenCount == 0);
        Assert.AreEqual("", _display.Faults);
    }

    /// <summary>Opens the first question with the keyboard.</summary>
    private async Task OpenAsync()
    {
        await SeeAsync(Row);
        Press(KeyNames.Down, KeyNames.Enter);
        await SeeAsync(Reason);
    }

    /// <summary>Allows a change that needs a confirmation.</summary>
    private async Task AllowAsync(int secondsLeft)
    {
        _settings.Change.Value = new SettingsChange(SettingsResult.Running, "confirming", NeedsConfirmation: true, SecondsLeft: secondsLeft);
        _settings.Ask(Samples.Question());
        await OpenAsync();
        await GetReadyAsync(Allow);
        Click(Allow);
        await SeeAsync($"come back in {secondsLeft} seconds.");
    }

    /// <summary>Lets the time pass that a person has to see a question for, until a button is there.</summary>
    private async Task GetReadyAsync(string button)
    {
        await SeeAsync(button);
        using var timeout = new CancellationTokenSource(s_timeout);
        while (Read().GetColor(button) != Palette.Text)
        {
            if (!_clock.IsWaiting(SettingsApp.ReadTime))
            {
                await Task.Delay(5, timeout.Token);
                continue;
            }
            _now.Advance(SettingsApp.ReadTime);

            // The time for a confirmation passes too. So a slow computer gets time to draw before the next second.
            for (int i = 0; i < 40 && Read().GetColor(button) != Palette.Text; i++) await Task.Delay(5, timeout.Token);
        }
    }

    private async Task PassSecondAsync()
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        while (!_clock.IsWaiting(TimeSpan.FromSeconds(1))) await Task.Delay(5, timeout.Token);
        _now.Advance(TimeSpan.FromSeconds(1));
    }

    private void Press(params ReadOnlySpan<string> keys)
    {
        foreach (string key in keys) Send(Key(key));
    }

    private void Click(string text)
    {
        (double x, double y) = PlaceOf(text);
        ClickAt(x, y);
    }

    private void ClickAt(double x, double y)
    {
        Send(new SurfaceEvent(Pointer: new PointerEvent(x, y)));
        Send(Button(true));
        Send(Button(false));
    }

    private void Send(SurfaceEvent e) => _display.Surface!.Send(e);

    private (double X, double Y) PlaceOf(string text) => Read().GetPlace(text, Samples.Width);

    private ScreenText Read()
    {
        lock (_display.Gate) return ScreenText.Read(_display.Surface?.Shown?.Pixels ?? [], Samples.Width, Samples.Height);
    }

    /// <summary>Waits until the screen has a text, in a color if there is one.</summary>
    private async Task SeeAsync(string text, uint? color = null)
    {
        try
        {
            await _display.WaitForAsync(() => Read() is var screen && screen.Has(text) && (color is null || screen.GetColor(text) == color), text);
        }
        catch (AssertFailedException exception)
        {
            throw new AssertFailedException($"{exception.Message}\n{Read()}", exception);
        }
    }

    private async Task ExpectRequestsAsync(params string[] requests)
    {
        using var timeout = new CancellationTokenSource(s_timeout);
        while (_settings.Requests.Length < requests.Length) await Task.Delay(5, timeout.Token);
        CollectionAssert.AreEqual(requests, _settings.Requests);
    }
}
