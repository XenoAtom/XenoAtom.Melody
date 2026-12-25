// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Dashboard;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SettingsApp.Tests;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The settings page on the machine. The test reads the screen as a person does, and uses the keyboard of the machine. The pictures that a person should look at stay in <c>out/settings-page</c>.
/// </summary>
[TestClass]
public sealed class SettingsPageTests : VmTest
{
    private const string Page = "melody.settings-page", Dashboard = "melody.dashboard", Demo = "melody.demo", Display = "melody.display", Time = "melody.time";
    private const string Allow = "Allow this change", Refuse = "Refuse", Keep = "Keep these settings", Interference = "A program types or moves the pointer.";

    [TestMethod]
    public async Task Only_a_person_answers_a_question()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk });
        IInput program = vm.Open<IInput>();
        await WaitForFrontAsync(vm, Dashboard); // A new app comes to the front.
        await OpenPageAsync(vm);
        await SeeAsync(vm, "melody.display", picture: "1-list");
        var edit = new SettingEdit("servers", SettingEditKind.Set, """["10.0.2.2:1123"]""");
        await using IAsyncEnumerator<SettingsChange> asked = await AskAsync(vm, Time, edit);

        // A program can type as if it was a keyboard, and nothing happens.
        await SeeAsync(vm, "test.probe asks to change melody.time.", picture: "2-list-with-a-question");
        await program.PressKeysAsync("Down");
        await program.PressKeysAsync("Enter");
        await SeeAsync(vm, Interference, picture: "3-a-program-types");
        await vm.PressKeysAsync("down");
        await vm.PressKeysAsync("ret");
        await SeeAsync(vm, "\"The probe asks.\"");
        await SeeAsync(vm, Allow, Palette.Text, picture: "4-question");
        for (int i = 0; i < 3; i++) await program.PressKeysAsync("Tab");
        await program.PressKeysAsync("Enter");
        await SeeAsync(vm, Interference);
        await SeeAsync(vm, Allow, Palette.Text); // Again after a second.
        Assert.AreEqual(0, (await vm.Device.GetSettingsAsync(Time)).Revision);

        // A person can.
        await ChooseAsync(vm, tabs: 3);
        await SeeAsync(vm, "The new settings are saved.", picture: "5-saved");
        Assert.AreEqual(SettingsResult.Saved, (await ReadToEndAsync(asked)).Result);
        SettingsRevision revision = (await ReadHistoryAsync(vm, Time))[0];
        Assert.AreEqual((1, "test.probe", null, Page, "The probe asks."), (revision.Revision, revision.By, revision.For, revision.AllowedBy, revision.Reason));

        await vm.PressKeysAsync("esc");
        await using IAsyncEnumerator<SettingsChange> again = await AskAsync(vm, Time, new SettingEdit("servers", SettingEditKind.Reset, null));
        await SeeAsync(vm, "test.probe asks to change melody.time.");
        await vm.PressKeysAsync("down");
        await vm.PressKeysAsync("ret");
        await SeeAsync(vm, Refuse, Palette.Text);
        await ChooseAsync(vm, tabs: 2);
        Assert.AreEqual(SettingsResult.Refused, (await ReadToEndAsync(again)).Result);
        await SeeAsync(vm, "Groups");
        Assert.AreEqual(1, (await vm.Device.GetSettingsAsync(Time)).Revision);
    }

    /// <summary>The dashboard opens the page, and the person needs nothing but the keyboard: for a list, for a mistake, and for a password that nobody sees.</summary>
    [TestMethod]
    public async Task A_person_changes_the_settings_of_the_machine()
    {
        const string password = "saddle-2f86d0ce"; // Nothing has this text by chance.
        using var disk = await VmDisk.CreatePreparedAsync();
        string log, serialLog;
        await using (MelodyVm vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk }))
        {
            await WaitForFrontAsync(vm, Dashboard);
            await vm.PressKeysAsync("s");
            await WaitForFrontAsync(vm, Page);

            // A list, first with a mistake.
            await OpenGroupAsync(vm, Time);
            await SeeAsync(vm, "servers: [], from: default", picture: "9-group");
            await ChooseRowAsync(vm, rows: 1);
            await SeeAsync(vm, "Each value has a field of its own.");
            await TypeAsync(vm, "10.0.2.2:x");
            await SeeAsync(vm, "> 10.0.2.2:x_");
            await SaveAsync(vm, fields: 2);
            await SeeAsync(vm, "This must be a name or an address", Palette.Bad, picture: "10-mistake");
            await vm.PressKeysAsync("backspace");
            await TypeAsync(vm, "1123");
            await SeeAsync(vm, "> 10.0.2.2:1123_", picture: "11-list");
            await SaveAsync(vm, fields: 2);
            await SeeAsync(vm, "The new settings are saved.");
            SettingsRevision revision = (await ReadHistoryAsync(vm, Time))[0];
            Assert.AreEqual((1, Page, null, null), (revision.Revision, revision.By, revision.For, revision.AllowedBy));
            Assert.AreEqual(new SettingValue("servers", "[\"10.0.2.2:1123\"]", "machine"), (await vm.Device.GetSettingsAsync(Time)).Values.Single());

            // Back to what the image has.
            await vm.PressKeysAsync("esc");
            await SeeAsync(vm, "servers: [\"10.0.2.2:1123\"], from: machine");
            await vm.PressKeysAsync("ret"); // It is still chosen.
            await SeeAsync(vm, "Reset", Palette.Text);
            await ChooseRowAsync(vm, rows: 3); // The other field, Save, Reset.
            await SeeAsync(vm, "The new settings are saved.");
            Assert.AreEqual("default", (await vm.Device.GetSettingsAsync(Time)).Values.Single().Source);

            // An account, and its password. Each picture is the same as before the first key of the password.
            Assert.IsNull((await GetVaultAsync(vm)).Password);
            await vm.PressKeysAsync("esc");
            await SeeAsync(vm, "servers: [], from: default");
            await vm.PressKeysAsync("esc");
            await OpenGroupAsync(vm, Vault);
            await SeeAsync(vm, "password: null, from: default");
            await ChooseRowAsync(vm, rows: 1);
            await SeeAsync(vm, "account of test.vault");
            await SaveAccountAsync("me", "me");
            await ChooseRowAsync(vm, rows: 1);
            await SeeAsync(vm, "It is for: account \"me\"");
            await SeeAsync(vm, "This page shows nothing of what you type");
            await SeeAsync(vm, "Save", Palette.Text);
            string before = await ReadScreenAsync(vm);
            await TypeAsync(vm, password);
            await vm.PressKeysAsync("ret");
            await SeeAsync(vm, "Again:    _", picture: "12-password");
            await TypeAsync(vm, password);
            await vm.PressKeysAsync("up");
            await SeeAsync(vm, "Password: _");
            Assert.AreEqual(before, await ReadScreenAsync(vm));
            await SaveAsync(vm, fields: 2);
            await SeeAsync(vm, "The new settings are saved.", picture: "13-password-saved");
            Assert.AreEqual(("me", Hash(password)), await ReadVaultAsync());
            await vm.PressKeysAsync("esc");
            await SeeAsync(vm, "password: (password), from: machine");

            // Another account, in the way that the page says.
            await SeeAsync(vm, "The password 'password' belongs to this. Reset the password first", picture: "14-account-with-password");
            await vm.PressKeysAsync("ret");
            await SeeAsync(vm, "Reset", Palette.Text);
            await ChooseRowAsync(vm, rows: 3);
            await SeeAsync(vm, "The new settings are saved.");
            Assert.AreEqual(("me", null), await ReadVaultAsync());
            await vm.PressKeysAsync("esc");
            await SeeAsync(vm, "password: null, from: default");
            await vm.PressKeysAsync("up");
            await vm.PressKeysAsync("ret");
            await SeeAsync(vm, "> me_");
            await SaveAccountAsync("2", "me2");
            await ChooseRowAsync(vm, rows: 1);
            await SeeAsync(vm, "It is for: account \"me2\"");
            await SeeAsync(vm, "Save", Palette.Text);
            await TypeAsync(vm, password);
            await vm.PressKeysAsync("ret");
            await SeeAsync(vm, "Again:    _");
            await TypeAsync(vm, password);
            await vm.PressKeysAsync("up");
            await SeeAsync(vm, "Password: _");
            await SaveAsync(vm, fields: 2);
            await SeeAsync(vm, "The new settings are saved.");
            Assert.AreEqual(("me2", Hash(password)), await ReadVaultAsync());

            async Task<(string, string?)> ReadVaultAsync() => await GetVaultAsync(vm) is var vault ? (vault.Account, vault.Password) : default;

            async Task SaveAccountAsync(string text, string account)
            {
                await TypeAsync(vm, text);
                await SeeAsync(vm, $"> {account}_");
                await SaveAsync(vm, fields: 1);
                await SeeAsync(vm, "The new settings are saved.");
                await vm.PressKeysAsync("esc");
                await SeeAsync(vm, $"account: \"{account}\", from: machine");
            }

            log = await vm.LogsAsync();
            await vm.PressPowerButtonAsync();
            await vm.WaitForPowerOffAsync(TimeSpan.FromSeconds(20));
            serialLog = vm.SerialLogPath;
        }
        Assert.Contains("melody.settings-page changes 'password' of test.vault.", log);
        Assert.DoesNotContain(password[^8..], log);
        Assert.DoesNotContain(password[^8..], await File.ReadAllTextAsync(serialLog));
        string[] places = await disk.FindAsync(password, contextLength: SecretsFileText.Length);
        Assert.IsNotEmpty(places);
        foreach (string place in places) Assert.AreEqual(SecretsFileText, place);
    }

    /// <summary>All windows stay open while the display changes how it makes its picture. The new way counts only after somebody has seen the screen.</summary>
    [TestMethod]
    public async Task The_display_changes_its_settings_and_all_windows_stay_open()
    {
        // The card of the VM has no GPU, so all windows are copied in both ways, and only the log tells them apart.
        const string off = "The display does not use the GPU anymore.", on = "The display can use the GPU from now on.";
        string[] apps = [Page, Demo, Dashboard];
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Image = await VmImage.WithTestServices, Disk = disk });
        IServices services = vm.Open<IServices>();
        await WaitForFrontAsync(vm, Dashboard);
        await services.StartAsync(Demo);
        await WaitForFrontAsync(vm, Demo);
        await OpenPageAsync(vm);
        (string, int?)[] processes = await GetProcessesAsync();

        // Somebody sees the screen.
        await using IAsyncEnumerator<SettingsChange> kept = await AllowAsync(new SettingEdit("useGpu", SettingEditKind.Set, "false"));
        await SeeAsync(vm, "Without an answer, the settings from before come back in", picture: "6-keep");
        await SeeAsync(vm, Keep, Palette.Text);
        await ChooseAsync(vm, tabs: 1);
        await SeeAsync(vm, "The new settings are saved.");
        Assert.AreEqual(SettingsResult.Saved, (await ReadToEndAsync(kept)).Result);
        await ExpectAsync(revision: 1, off);

        // Nobody does.
        await vm.PressKeysAsync("esc");
        await using IAsyncEnumerator<SettingsChange> expired = await AllowAsync(new SettingEdit("useGpu", SettingEditKind.Set, "true"));
        await SeeAsync(vm, "Without an answer, the settings from before come back in");
        await ExpectAsync(revision: 1, off, on);
        await SeeAsync(vm, "The change is undone, and the settings from before count again.", picture: "7-undone", limit: TimeSpan.FromSeconds(120));
        Assert.AreEqual(SettingsResult.Undone, (await ReadToEndAsync(expired)).Result);
        await ExpectAsync(revision: 1, off, on, off);

        // The person makes the change without a question of others, and has to confirm it too.
        await vm.PressKeysAsync("esc");
        await OpenGroupAsync(vm, Display);
        await SeeAsync(vm, "useGpu: false, from: machine");
        await ChooseRowAsync(vm, rows: 1);
        await SeeAsync(vm, "(x) false");
        await vm.PressKeysAsync("up");
        await vm.PressKeysAsync("ret");
        await SeeAsync(vm, "(x) true", picture: "8-choice");
        await SeeAsync(vm, "Save", Palette.Text);
        await vm.PressKeysAsync("ret");
        await SeeAsync(vm, Keep, Palette.Text);
        await ChooseAsync(vm, tabs: 1);
        await SeeAsync(vm, "The new settings are saved.");
        await ExpectAsync(revision: 2, off, on, off, on);

        // Each window can still be used.
        await vm.PressKeysAsync("esc");
        await SeeAsync(vm, "useGpu: true, from: machine");
        await vm.PressKeysAsync("esc");
        await SeeAsync(vm, "Groups");
        await vm.PressKeysAsync("alt", "tab");
        await WaitForFrontAsync(vm, Demo);
        await vm.PressKeysAsync("esc");
        await RetryAsync("the end of the demo", async cancellationToken => (await GetStatusAsync(services, Demo, cancellationToken) is { State: ServiceState.Stopped } status, 0));

        async Task<IAsyncEnumerator<SettingsChange>> AllowAsync(SettingEdit edit)
        {
            IAsyncEnumerator<SettingsChange> asked = await AskAsync(vm, Display, edit);
            await SeeAsync(vm, "test.probe asks to change melody.display.");
            await vm.PressKeysAsync("down");
            await vm.PressKeysAsync("ret");
            await SeeAsync(vm, Allow, Palette.Text);
            await ChooseAsync(vm, tabs: 3);
            return asked;
        }

        async Task ExpectAsync(int revision, params string[] ways)
        {
            await RetryAsync("all windows", async cancellationToken =>
            {
                SurfaceInfo[] surfaces = await vm.Open<IDisplay>().ListSurfacesAsync(cancellationToken);
                return (surfaces.Select(static surface => surface.App).SequenceEqual(apps) && surfaces[0].HasFocus, surfaces);
            });
            await RetryAsync($"the way '{ways[^1]}'", async _ =>
            {
                string[] texts = [.. (await ReadAsync(vm.Open<ILog>(), new LogQuery(Component: Display))).Select(static entry => entry.Text).Where(static text => text is off or on)];
                return (texts.SequenceEqual(ways), texts);
            });
            Assert.AreEqual(revision, (await vm.Device.GetSettingsAsync(Display)).Revision);
            CollectionAssert.AreEqual(processes, await GetProcessesAsync(), "Nothing has started again.");
        }

        async Task<(string, int?)[]> GetProcessesAsync() => [.. (await services.ListAsync()).Where(service => apps.Append(Display).Contains(service.Id)).Select(static service => (service.Id, service.ProcessId))];
    }

    private async Task OpenPageAsync(MelodyVm vm)
    {
        await vm.Open<IServices>().StartAsync(Page);
        await WaitForFrontAsync(vm, Page);
        await SeeAsync(vm, "Groups");
    }

    /// <summary>Chooses a button with the keyboard. The page never has one chosen at first.</summary>
    private static async Task ChooseAsync(MelodyVm vm, int tabs)
    {
        for (int i = 0; i < tabs; i++) await vm.PressKeysAsync("tab");
        await vm.PressKeysAsync("ret");
    }

    /// <summary>Goes down in a list, and opens what is there.</summary>
    private static async Task ChooseRowAsync(MelodyVm vm, int rows)
    {
        for (int i = 0; i < rows; i++) await vm.PressKeysAsync("down");
        await vm.PressKeysAsync("ret");
    }

    /// <summary>Opens a group of the list, in which nothing is chosen.</summary>
    private async Task OpenGroupAsync(MelodyVm vm, string group)
    {
        await SeeAsync(vm, group);
        List<SettingsGroup> groups = [];
        while (await vm.Open<ISettings>().ListAsync(groups.LastOrDefault()?.Name) is { Length: > 0 } next) groups.AddRange(next);
        await ChooseRowAsync(vm, groups.FindIndex(item => item.Name == group) + 1);
    }

    /// <summary>Types a text on the US keyboard of the machine.</summary>
    private static async Task TypeAsync(MelodyVm vm, string text)
    {
        foreach (char c in text) await vm.PressKeysAsync(c switch { ':' => ["shift", "semicolon"], '.' => ["dot"], '-' => ["minus"], _ => [c.ToString()] });
    }

    /// <summary>Saves what is in an editor, whose first field is chosen. Enter goes through the fields to the button.</summary>
    private async Task SaveAsync(MelodyVm vm, int fields)
    {
        await SeeAsync(vm, "Save", Palette.Text);
        for (int i = 0; i <= fields; i++) await vm.PressKeysAsync("ret");
    }

    private static async Task<string> ReadScreenAsync(MelodyVm vm)
    {
        VmScreenshot screen = await vm.ScreenshotAsync();
        return ScreenText.Read(screen.Pixels, screen.Picture.Width, screen.Picture.Height).ToString();
    }

    /// <summary>Has a service ask a person, and waits until the question is open.</summary>
    private async Task<IAsyncEnumerator<SettingsChange>> AskAsync(MelodyVm vm, string group, SettingEdit edit)
    {
        IAsyncEnumerator<SettingsChange> asked = vm.Open<IProbe>().AskAsync(group, edit, TestContext.CancellationToken).GetAsyncEnumerator();
        Assert.IsTrue(await asked.MoveNextAsync());
        Assert.AreEqual("asking", asked.Current.Step, asked.Current.Error);
        return asked;
    }

    private static async Task<SettingsChange> ReadToEndAsync(IAsyncEnumerator<SettingsChange> asked)
    {
        SettingsChange last = asked.Current;
        while (await asked.MoveNextAsync()) last = asked.Current;
        return last;
    }

    private static async Task<List<SettingsRevision>> ReadHistoryAsync(MelodyVm vm, string group)
    {
        var history = new List<SettingsRevision>();
        await foreach (SettingsRevision revision in vm.Open<ISettings>().GetHistoryAsync(group)) history.Add(revision);
        return history;
    }

    /// <summary>Waits until the screen has a text.</summary>
    /// <param name="vm">The machine.</param>
    /// <param name="text">The text.</param>
    /// <param name="color">Its color, or <see langword="null"/> for each one. A button that can be chosen has the one of <see cref="Palette.Text"/>.</param>
    /// <param name="picture">The name under which the picture is kept, or <see langword="null"/>.</param>
    /// <param name="limit">How long this can take, or <see langword="null"/> for the usual time.</param>
    private async Task SeeAsync(MelodyVm vm, string text, uint? color = null, string? picture = null, TimeSpan? limit = null)
    {
        long start = TimeProvider.System.GetTimestamp();
        while (true)
        {
            try
            {
                VmScreenshot seen = await RetryAsync($"'{text}' on the screen", async _ =>
                {
                    VmScreenshot screen = await vm.ScreenshotAsync();
                    ScreenText page = ScreenText.Read(screen.Pixels, screen.Picture.Width, screen.Picture.Height);
                    bool isSeen = page.Has(text) && (color is null || page.GetColor(text) == color);
                    if (!isSeen) File.Delete(screen.Path);
                    return isSeen ? (true, screen) : throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, page.ToString());
                });
                if (picture is null) return;
                string folder = Directory.CreateDirectory(Path.Combine(VmRun.Current.RepositoryRoot, "out", "settings-page")).FullName;
                File.Copy(seen.Path, Path.Combine(folder, $"{picture}.png"), overwrite: true);
                return;
            }
            catch (AssertFailedException) when (limit is { } time && TimeProvider.System.GetElapsedTime(start) < time)
            {
                // The usual time is over, but not this one.
            }
        }
    }
}
