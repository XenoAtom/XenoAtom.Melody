// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Dashboard;

namespace XenoAtom.Melody.SettingsApp.Tests;

// A person changes the settings on the page.
public sealed partial class SettingsAppTests
{
    private const string Save = "Save", Reset = "Reset", Type = "Type the value.";

    [TestMethod]
    public Task Editor_ChangesAValue() => RunAsync(async () =>
    {
        await EditAsync("count");
        await SeeAsync("Now: 4, from: machine");
        await SeeAsync("> 4_");
        Press(KeyNames.Backspace);
        Write("10");
        await SeeAsync("> 10_");
        Press(KeyNames.Enter); // Goes to the button.
        await GetReadyAsync(Save);
        Press(KeyNames.Enter);
        await ExpectRequestsAsync("Set melody.time 1-5 count 10");
        await SeeAsync("System checks the change.");
        _settings.Change.Value = new SettingsChange(SettingsResult.Saved, "saved", Revision: 3);
        await SeeAsync("The new settings are saved.");
        Press(KeyNames.Escape);
        await SeeAsync("count: 4, from: machine");
        Press(KeyNames.Enter); // The same setting is still chosen.
        await SeeAsync("> 4_");
    });

    [TestMethod]
    public Task Editor_ChangesAChoiceWithThePointer() => RunAsync(async () =>
    {
        await EditAsync("mode");
        await SeeAsync("(x) Fast  In a hurry.");
        Click("( ) Slow  With care.");
        await SeeAsync("(x) Slow  With care.");
        await SeeAsync("( ) Fast  In a hurry.");
        Assert.IsEmpty(_settings.Requests);
        await GetReadyAsync(Save);
        Click(Save);
        await ExpectRequestsAsync("Set melody.time 1-5 mode \"Slow\"");
    });

    /// <summary>The keyboard begins at the present value.</summary>
    [TestMethod]
    public Task Editor_ChangesAChoiceWithTheKeyboard() => RunAsync(async () =>
    {
        await EditAsync("mode");
        await SeeAsync("(x) Fast  In a hurry.");
        await GetReadyAsync(Save);
        Press(KeyNames.Down, KeyNames.Enter);
        await SeeAsync("(x) Slow  With care.");
        Press(KeyNames.Enter); // Goes on with the button.
        await ExpectRequestsAsync("Set melody.time 1-5 mode \"Slow\"");
    });

    [TestMethod]
    public Task Editor_ChangesAList() => RunAsync(async () =>
    {
        await EditAsync("servers");
        await SeeAsync("> a.example_");
        Press([.. Enumerable.Repeat(KeyNames.Backspace, "a.example".Length)]);
        Press(KeyNames.Down, KeyNames.Down);
        Write("c.example");
        await SeeAsync("> c.example_");
        await GetReadyAsync(Save);
        Press(KeyNames.Enter, KeyNames.Enter); // All three have a value or had one, so there is no other field.
        await ExpectRequestsAsync("""Set melody.time 1-5 servers ["b.example","c.example"]""");
    });

    [TestMethod]
    public Task Reset_RemovesWhatTheMachineSets() => RunAsync(async () =>
    {
        await EditAsync("mode");
        await GetReadyAsync(Save);
        Assert.IsFalse(Read().Has(Reset), "This machine does not set it.");
        Press(KeyNames.Escape);
        await SeeAsync("mode: \"Fast\", from: image");
        Press(KeyNames.Escape);
        await EditAsync("count");
        await GetReadyAsync(Reset);
        Click(Reset);
        await ExpectRequestsAsync("Reset melody.time 1-5 count");
    });

    /// <summary>System is not asked for something that it would refuse, and the person does not type it again.</summary>
    [TestMethod]
    public Task WrongValue_StaysInTheEditor() => RunAsync(async () =>
    {
        await EditAsync("count");
        Write("2");
        await SeeAsync("> 42_");
        await GetReadyAsync(Save);
        Click(Save);
        await SeeAsync("10", Palette.Bad);
        await SeeAsync("> 42_");
        Assert.IsEmpty(_settings.Requests);
        Press(KeyNames.Backspace, KeyNames.Backspace);
        Write("5");
        await SeeAsync("> 5_");
        Press(KeyNames.Enter, KeyNames.Enter);
        await ExpectRequestsAsync("Set melody.time 1-5 count 5");
    });

    [TestMethod]
    public Task ChangeOfAnEditorThatSystemRefuses_GoesBackToTheText() => RunAsync(async () =>
    {
        _settings.OnChange = static () => Task.FromResult<SettingProblem[]>([new("count", "It is too much for this machine.")]);
        await EditAsync("count");
        Press(KeyNames.Backspace);
        Write("9");
        await SeeAsync("> 9_"); // Save counts only for a value that was on the screen.
        await GetReadyAsync(Save);
        Click(Save);
        await SeeAsync("count: It is too much for this machine.");
        await SeeAsync("Nothing was changed.");
        Click("Edit again");
        await SeeAsync("> 9_");
        _settings.OnChange = static () => Task.FromResult<SettingProblem[]>([]);
        await GetReadyAsync(Save);
        Click(Save);
        await ExpectRequestsAsync("Set melody.time 1-5 count 9", "Set melody.time 1-5 count 9"); // Another change, and not the same again.
    });

    /// <summary>Somebody else changes the settings while a person types. The text stays, and the person has to see the new values before the change counts.</summary>
    [TestMethod]
    public Task NewValues_NeedAnotherLook() => RunAsync(async () =>
    {
        await EditAsync("count");
        Press(KeyNames.Backspace);
        Write("7");
        await SeeAsync("> 7_");
        await GetReadyAsync(Save);
        _settings.Values.Value = Samples.State with { View = "1-6", Values = [new("count", "5", "machine")] };
        await SeeAsync("Now: 5, from: machine");
        Assert.AreEqual(Palette.MutedText, Read().GetColor(Save));
        Press(KeyNames.Enter, KeyNames.Enter);
        await SeeAsync("> 7");
        await GetReadyAsync(Save);
        Assert.IsEmpty(_settings.Requests);
        Click(Save);
        await ExpectRequestsAsync("Set melody.time 1-6 count 7");
    });

    /// <summary>What the page needs for a change can go away while a person types.</summary>
    [TestMethod]
    public Task EditorThatIsNotPossibleAnyMore_SaysWhy() => RunAsync(async () =>
    {
        await EditAsync("count");
        await GetReadyAsync(Save);
        _settings.Values.Value = Samples.State with { Trial = new("melody.devlink", "desk", null, 9) };
        await SeeAsync("Another change of this group runs now.");
        Assert.AreEqual(Palette.MutedText, Read().GetColor(Save));
        Write("2");
        await SeeAsync("> 42");
        _settings.Values.Value = Samples.State with { Values = [new("count", "4", "command-line")] };
        await SeeAsync("The kernel command line sets this");
        Assert.IsFalse(Read().Has(Save));
        Write("3");
        Press(KeyNames.Enter);
        _settings.Values.Value = Samples.State;
        await SeeAsync("> 42");
        Assert.IsEmpty(_settings.Requests);
    });

    [TestMethod]
    public Task FirstPasswordKey_NeedsTheNewAccountOnScreen() => RunAsync(async () =>
    {
        await EditAsync("password");
        await GetReadyAsync(Save);
        _display.IsAutomatic = false;
        _settings.Values.Value = Create(account: "other");
        await _display.WaitForAsync(() => _display.Surface!.Waiting.Count > 0);
        Write("first");
        ResumeDisplay();
        await SeeAsync("It is for: account \"other\"");
        await GetReadyAsync(Save);
        Click(Save);
        await _display.WaitForAsync(() => Read().Has("There is no password yet.") || Read().Has("The two texts are not the same."));
        Assert.IsTrue(Read().Has("There is no password yet."));
        Assert.IsEmpty(_settings.Requests);
    });

    [TestMethod]
    public Task Save_NeedsTheChangedValueOnScreen() => RunAsync(async () =>
    {
        await EditAsync("count");
        await GetReadyAsync(Save);
        _display.IsAutomatic = false;
        Press(KeyNames.Backspace);
        Write("6");
        Click(Save);
        Press(KeyNames.Escape);
        ResumeDisplay();
        await _display.WaitForAsync(() => Read().Has("System checks the change.") || Read().Has("count: 4, from: machine"));
        Assert.IsEmpty(_settings.Requests);
    });

    [TestMethod]
    public Task HeldKeyFromTheGroup_CannotBeginTyping() => RunAsync(async () =>
    {
        await EditAsync("count");
        await GetReadyAsync(Save);
        Send(new SurfaceEvent(Key: new KeyEvent("1", 28, IsDown: true, IsRepeat: true, KeyModifiers.None, "1")));
        Write("2");
        await _display.WaitForAsync(() => Read().Has("> 42_") || Read().Has("> 412_"));
        Assert.IsTrue(Read().Has("> 42_"));
    });

    /// <summary>A person can hold Backspace to remove a text, in the field where the key was pressed. In a password, nobody would see how much is left.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task HeldKey_GoesOnInItsFieldOnly(bool isPassword) => RunAsync(async () =>
    {
        await EditAsync(isPassword ? "password" : "servers");
        await GetReadyAsync(Save);
        SurfaceEvent held = Key("X", "x"), again = held with { Key = held.Key! with { IsRepeat = true } };
        SurfaceEvent backspace = Key(KeyNames.Backspace), backspaceAgain = backspace with { Key = backspace.Key! with { IsRepeat = true } };
        if (isPassword)
        {
            foreach (string text in (string[])["Password:", "Again:"])
            {
                Click(text);
                Write("s3cre");
                foreach (SurfaceEvent e in (SurfaceEvent[])[held, again, again, backspace, backspaceAgain, backspaceAgain]) Send(e);
                Write("t");
            }
            await SeeAsync("Again:    _");
            Click(Save);
            await ExpectRequestsAsync("password melody.time 1-5 password");
            CollectionAssert.AreEqual((string[])["s3cret"], _settings.Passwords);
            return;
        }
        foreach (SurfaceEvent e in (SurfaceEvent[])[held, again, again]) Send(e);
        await SeeAsync("> a.examplexxx_");
        foreach (SurfaceEvent e in (SurfaceEvent[])[backspace, backspaceAgain, backspaceAgain, backspaceAgain]) Send(e);
        await SeeAsync("> a.exampl_");
        Press(KeyNames.Down);
        foreach (SurfaceEvent e in (SurfaceEvent[])[backspaceAgain, again]) Send(e);
        Write("y");
        await SeeAsync("> b.exampley_");
        Assert.IsTrue(Read().Has("> a.exampl"));
    });

    private void ResumeDisplay()
    {
        lock (_display.Gate)
        {
            _display.IsAutomatic = true;
            while (_display.Surface!.Waiting.Count > 0) _display.Surface.Show();
        }
    }

    [TestMethod]
    public Task NewSchema_DoesNotReuseFieldsOfAnEarlierType() => RunAsync(async () =>
    {
        await EditAsync("count");
        await GetReadyAsync(Save);
        _settings.Schema = Samples.Schema.Replace("\"type\": \"integer\", \"format\": \"int32\", \"minimum\": 1, \"maximum\": 10, \"default\": 3", "\"type\": \"string\", \"default\": \"three\"", StringComparison.Ordinal);
        _settings.Values.Value = Samples.State with { View = "1-6", Values = [new("count", "\"five\"", "machine")] };
        await _display.WaitForAsync(() => Read().Has("The type of this setting has changed.") || Read().Has("Now: \"five\""));
        Assert.IsFalse(Read().Has(Save));
        Assert.IsFalse(Read().Has(Reset));
    });

    [TestMethod]
    public Task NewValues_DeselectAnEarlierSave() => RunAsync(async () =>
    {
        await EditAsync("count");
        await GetReadyAsync(Save);
        Press(KeyNames.Enter);
        await SeeAsync("Tab goes to the next field or button.");
        _settings.Values.Value = Create(count: 5);
        await SeeAsync("Now: 5, from: machine");
        await GetReadyAsync(Save);
        Press(KeyNames.Enter, KeyNames.Escape);
        await _display.WaitForAsync(() => Read().Has("System checks the change.") || Read().Has("count: 5, from: machine"));
        Assert.IsEmpty(_settings.Requests);
    });

    [TestMethod]
    public Task Program_CannotTypeOrSave() => RunAsync(async () =>
    {
        await EditAsync("count");
        await GetReadyAsync(Save);
        Send(Key("9", "9") with { IsFromProgram = true });
        await SeeAsync("A program types or moves the pointer.");
        Assert.IsTrue(Read().Has("> 4"));
        foreach (string key in (string[])[KeyNames.Tab, KeyNames.Tab, KeyNames.Enter]) Send(Key(key) with { IsFromProgram = true });
        await GetReadyAsync(Save);
        Press(KeyNames.Enter, KeyNames.Escape); // Nothing is chosen any more.
        await SeeAsync("count: 4, from: machine");
        Assert.IsEmpty(_settings.Requests);
    });

    /// <summary>A key that was meant for another app is neither a text nor an answer.</summary>
    [TestMethod]
    public Task EditorAfterAnotherApp_WaitsForAChoice() => RunAsync(async () =>
    {
        await EditAsync("count");
        Write("2");
        await SeeAsync("> 42_");
        Send(new SurfaceEvent(HasFocus: false));
        Send(new SurfaceEvent(HasFocus: true));
        await SeeAsync("Tab goes to the next field or button.");
        Write("7");
        Press(KeyNames.Enter, KeyNames.Tab);
        await SeeAsync("> 42_");
        Assert.IsEmpty(_settings.Requests);
    });

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task LostAnswerToAChange_AsksForTheSameOneAgain(bool isPassword) => RunAsync(async () =>
    {
        int count = 0;
        _settings.OnChange = async () =>
        {
            if (++count > 1) return [];
            _settings.Values.Value = Create(account: "other"); // It is too late to change what the person has decided.
            await JsonRpcConnection.Current!.CloseAsync(new JsonRpcException(JsonRpcErrorCodes.Unavailable, "The connection is lost."));
            return [];
        };
        await EditAsync(isPassword ? "password" : "count");
        if (isPassword) await WritePasswordAsync("s3cret", "s3cret");
        await GetReadyAsync(Save);
        Click(Save);
        string request = isPassword ? "password melody.time 1-5 password" : "Set melody.time 1-5 count 4";
        await ExpectRequestsAsync(request, $"{request} again");
        if (isPassword) CollectionAssert.AreEqual((string[])["s3cret", "s3cret"], _settings.Passwords);
        _settings.Change.Value = new SettingsChange(SettingsResult.Saved, "saved", Revision: 3);
        await SeeAsync("The new settings are saved.");
    });

    /// <summary>No picture has anything of the password: each one is the same as before the person has typed.</summary>
    [TestMethod]
    public Task Password_IsNeverOnTheScreen() => RunAsync(async () =>
    {
        await EditAsync("password");
        await GetReadyAsync(Save);
        await SeeAsync("Password: _");
        string before = Read().ToString();
        Write("s3cret");
        Press(KeyNames.Down);
        await SeeAsync("Again:    _");
        Write("s3cret");
        Press(KeyNames.Up);
        await SeeAsync("Password: _");
        Assert.AreEqual(before, Read().ToString());
        Press(KeyNames.Enter, KeyNames.Enter, KeyNames.Enter);
        await ExpectRequestsAsync("password melody.time 1-5 password");
        CollectionAssert.AreEqual((string[])["s3cret"], _settings.Passwords);
        await SeeAsync("System checks the change.");
    });

    [TestMethod]
    public Task PasswordsThatAreDifferent_StartAgain() => RunAsync(async () =>
    {
        await EditAsync("password");
        await WritePasswordAsync("s3cret", "secret");
        await GetReadyAsync(Save);
        Click(Save);
        await SeeAsync("The two texts are not the same.");
        await WritePasswordAsync("abc", "abc");
        Click(Save);
        await SeeAsync("4", Palette.Bad); // At least four characters.
        Assert.IsEmpty(_settings.Requests);
        await WritePasswordAsync("abcd", "abcd"); // Nothing of before is there any more.
        Click(Save);
        await ExpectRequestsAsync("password melody.time 1-5 password");
        CollectionAssert.AreEqual((string[])["abcd"], _settings.Passwords);
    });

    /// <summary>Nobody sees which part of the password is there after an interruption, so nothing of it stays.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task Password_IsForgottenAfterAnInterruption(bool isProgram) => RunAsync(async () =>
    {
        await EditAsync("password");
        await WritePasswordAsync("s3cret", "s3cret");
        Send(isProgram ? Key("9", "9") with { IsFromProgram = true } : new SurfaceEvent(HasFocus: false));
        await SeeAsync("Another app or a program came in between. Type the password again.");
        if (!isProgram) Send(new SurfaceEvent(HasFocus: true));
        await GetReadyAsync(Save);
        Click(Save);
        await SeeAsync("There is no password yet.", Palette.Bad);
        Assert.IsEmpty(_settings.Requests);
        await WritePasswordAsync("other", "other");
        Click(Save);
        await ExpectRequestsAsync("password melody.time 1-5 password");
        CollectionAssert.AreEqual((string[])["other"], _settings.Passwords);
    });

    /// <summary>
    /// A password is only for the settings under which the person began to type it. Otherwise it could go to an account or a server that the person has not seen, because System takes the values of the request for it.
    /// </summary>
    [TestMethod]
    [DataRow("account", false)]
    [DataRow("account", true)]
    [DataRow("count", true)]
    [DataRow("connection", false)]
    [DataRow("connection", true)]
    [DataRow("trial", true)]
    public Task Password_IsOnlyForTheSettingsThatThePersonHasSeen(string change, bool isComplete) => RunAsync(async () =>
    {
        await EditAsync("password");
        await GetReadyAsync(Save);
        await WritePasswordAsync("s3cret", isComplete ? "s3cret" : string.Empty);
        Press(KeyNames.Up);
        await SeeAsync("Password: _"); // So the app has seen the keys.
        string view = "1-5";
        switch (change)
        {
            case "connection":
                _settings.Values.Fail(JsonRpcErrorCodes.Unavailable, "System does not answer.");
                await SeeAsync("System does not answer.");
                await PassSecondAsync();
                break;
            case "trial":
                _settings.Values.Value = Create(account: "other") with { Trial = new("melody.devlink", "desk", null, 9) };
                await SeeAsync("Another change of this group runs now.");
                _settings.Values.Value = Samples.State; // It is undone.
                break;
            default:
                view = "1-6";
                _settings.Values.Value = change == "account" ? Create(account: "other") : Create(count: 5);
                break;
        }
        await SeeAsync("The settings can have changed since you began to type.", Palette.Bad);

        // The rest of what the person types is not another password, and the way to the button is gone too.
        Write("ret");
        Press(KeyNames.Enter, KeyNames.Enter, KeyNames.Enter);
        await GetReadyAsync(Save);
        await SeeAsync("The settings can have changed since you began to type.", Palette.Bad);
        Click(Save);
        await SeeAsync("There is no password yet.", Palette.Bad);
        Assert.IsEmpty(_settings.Requests);
        await WritePasswordAsync("another", "another");
        Click(Save);
        await ExpectRequestsAsync($"password melody.time {view} password");
        CollectionAssert.AreEqual((string[])["another"], _settings.Passwords);
    });

    /// <summary>The page shows the settings of the other change then, and nobody knows whether they stay.</summary>
    [TestMethod]
    public Task Password_CannotBeTypedDuringAnotherChange() => RunAsync(async () =>
    {
        await EditAsync("password");
        _settings.Values.Value = Create(account: "other") with { Trial = new("melody.devlink", "desk", null, 9) };
        await SeeAsync("Another change of this group runs now.");
        Assert.IsFalse(Read().Has("Password: _"), "It has no cursor, so nobody expects that it takes a text.");
        Write("s3cret");
        Press(KeyNames.Enter, KeyNames.Down);
        Write("s3cret");
        await WaitForEventsDuringAnotherChangeAsync();
        _settings.Values.Value = Samples.State;
        await SeeAsync("Password: _");
        await GetReadyAsync(Save);
        Click(Save);
        await SeeAsync("There is no password yet.", Palette.Bad);
        Assert.IsEmpty(_settings.Requests);
    });

    /// <summary>A text that everybody can see stays when the display starts again. Of a password, nothing does.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task DisplayThatComesBack_NeedsAChoiceInTheEditor(bool isPassword) => RunAsync(async () =>
    {
        await EditAsync(isPassword ? "password" : "count");
        await GetReadyAsync(Save);
        Write("2");
        if (isPassword) Press(KeyNames.Down);
        await SeeAsync(isPassword ? "Again:    _" : "> 42_"); // So the app has seen the key.
        await _display.RestartAsync();
        Send(new SurfaceEvent(HasFocus: true));
        await SeeAsync(Save, Palette.MutedText);
        await SeeAsync(isPassword ? "Type the password again." : "> 42");
        await GetReadyAsync(Save);
        Press(KeyNames.Enter, KeyNames.Space); // Nothing is chosen.
        Write("3");
        await SeeAsync("Tab goes to the next field or button.");
        Assert.IsEmpty(_settings.Requests);
        Click(Save);
        if (isPassword) await SeeAsync("There is no password yet.");
        else await SeeAsync("> 42_"); // It is too large, and still there.
        Assert.IsEmpty(_settings.Requests);
    });

    /// <summary>The page shows the values, and says why it cannot change them, before a person types something for nothing.</summary>
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public Task GroupThatThePageCannotChange_HasNoEditors(bool isRisky) => RunAsync(async () =>
    {
        if (isRisky) _settings.Schema = Samples.RiskySchema;
        else _settings.Values.Value = Samples.State with { IsReadOnly = true, Notice = "Nothing can change in the rescue mode." };
        await SeeAsync("Where the time comes from.");
        Click("Where the time comes from.");
        await SeeAsync(isRisky ? "A change of this group can make the machine less safe." : "Nothing can change in the rescue mode.");
        await SeeAsync("isOn: true, from: default");
        Click("isOn: true, from: default");
        Press(KeyNames.Down, KeyNames.Tab, KeyNames.Enter);
        await SeeAsync("Groups"); // The only thing to choose is the way back.
        Assert.IsEmpty(_settings.Requests);
    });

    /// <summary>Creates the settings after a change of somebody else.</summary>
    private static SettingsState Create(string account = "me", int count = 4) => Samples.State with
    {
        View = "1-6",
        Values = [.. Samples.State.Values.Select(value => value.Path switch { "account" => value with { Value = $"\"{account}\"" }, "count" => value with { Value = count.ToString(CultureInfo.InvariantCulture) }, _ => value })],
    };

    private static SurfaceEvent Key(string name, string text) => new(Key: new KeyEvent(name, 28, IsDown: true, IsRepeat: false, KeyModifiers.None, text));

    /// <summary>Opens the editor of a setting with the keyboard.</summary>
    private async Task EditAsync(string setting)
    {
        await SeeAsync("Where the time comes from.");
        Click("Where the time comes from.");
        await SeeAsync("isOn: true, from: default");
        string[] rows = ["isOn", "mode", "count", "zone", "servers", "password"];
        Press([.. Enumerable.Repeat(KeyNames.Down, Array.IndexOf(rows, setting) + 1), KeyNames.Enter]);
        await SeeAsync($"{setting} of melody.time");
        await SeeAsync("Now: ");
    }

    /// <summary>Waits until the app has seen all events. A key that does nothing changes no picture, but the pointer that comes after it changes its cursor.</summary>
    private async Task WaitForEventsDuringAnotherChangeAsync()
    {
        FakeSurface surface = _display.Surface!;
        foreach ((string text, bool isButton) in ((string, bool)[])[("Another change of this group", false), ("Cancel", true)])
        {
            (double x, double y) = PlaceOf(text);
            Send(new SurfaceEvent(Pointer: new PointerEvent(x, y)));
            await _display.WaitForAsync(() => surface.Cursors.LastOrDefault() is "Hand" == isButton, text);
        }
    }

    /// <summary>Types into the field that is chosen.</summary>
    private void Write(string text)
    {
        foreach (char c in text) Send(Key(char.ToUpperInvariant(c).ToString(), c.ToString()));
    }

    /// <summary>Types a password into both fields.</summary>
    private async Task WritePasswordAsync(string first, string second)
    {
        Click("Password:");
        Write(first);
        Click("Again:");
        await SeeAsync("Again:    _");
        Write(second);
    }
}
