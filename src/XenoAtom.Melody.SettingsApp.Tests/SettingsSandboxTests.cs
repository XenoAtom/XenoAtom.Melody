// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.SettingsApp.Tests;

/// <summary>The app in its real sandbox, with what the image grants to it. It needs root on Melody's kernel.</summary>
[TestClass]
public sealed class SettingsSandboxTests
{
    private readonly FakeDisplay _display = new() { IsAutomatic = true, Size = new SurfaceSize(Samples.Width, Samples.Height) };
    private readonly FakeSettings _settings = new();

    [TestMethod]
    public async Task Page_ShowsTheGroupsAndTheQuestions()
    {
        using var machine = new SandboxMachine();
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, ServiceManifest.FileName)));
        await using SandboxedService app = machine.Spawn(manifest, new ServiceRule
        {
            Id = manifest.Id, Uid = 913, Contracts = ["melody.display", "melody.settings/read", "melody.settings/change"], Limits = new() { MemoryMiB = 128 },
        });
        app.Provide<IDisplay>("melody.display", _display, maxAttachments: 16);
        app.Provide<ISettings>("melody.settings", _settings);
        await app.StartAsync();

        _settings.Ask(Samples.Question());
        var state = new PageState { Groups = _settings.Groups, Proposals = [Samples.Question().Proposal] };
        await _display.WaitForAsync(() => _display.Surface?.Shown?.Pixels.AsSpan().SequenceEqual(Samples.Draw(state)) is true, "the list of the settings");

        await app.Process.StopAsync(default);
        Assert.AreEqual(0, (await app.WaitForExitAsync()).ExitCode, app.ReadMessages());
        Assert.AreEqual("", _display.Faults);
    }
}
