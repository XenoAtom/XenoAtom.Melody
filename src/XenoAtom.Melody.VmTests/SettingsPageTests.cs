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

        // Each window can still be used.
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
