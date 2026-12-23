// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux.Process;
using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.CubeApp.Tests;

/// <summary>The cube in its real sandbox, with the driver of the image and a display that the test plays. It needs root on Melody's kernel.</summary>
[TestClass]
[DoNotParallelize] // Each one draws with all CPUs.
public sealed class CubeSandboxTests
{
    private const string Drivers = "/etc/vulkan/icd.d";
    private const int Width = 320, Height = 200;
    private const uint Background = 0x080D17; // What the cube clears with.

    // Only the VM of the tests has it. The files of another machine must not change.
    private static bool IsTestMachine => Environment.GetEnvironmentVariable("MELODY_TEST_CGROUP_ROOT") is not null;

    private readonly FakeDisplay _display = new() { IsAutomatic = true };

    /// <summary>
    /// The loader of Vulkan finds its drivers in <c>/usr/share/vulkan</c>, which the sandbox does not show. It also looks in <c>/etc</c>, which the sandbox shows. This method can go when System
    /// shows the first one to the class <c>gpu</c>.
    /// </summary>
    [ClassInitialize]
    public static void ShowTheDrivers(TestContext context)
    {
        if (IsTestMachine) SandboxMachine.Shell($"mkdir -p {Drivers} && cp /usr/share/vulkan/icd.d/*.json {Drivers}");
    }

    [ClassCleanup]
    public static void HideTheDrivers()
    {
        if (IsTestMachine) SandboxMachine.Shell($"rm -r {Drivers}");
    }

    [TestMethod]
    public async Task Cube_TurnsInTheMiddle_AndFollowsTheSize()
    {
        using var machine = new SandboxMachine();
        await using SandboxedService app = await StartAsync(machine);
        await WaitForImagesAsync(app, 3);
        uint[] first = GetPixels(Width, Height);
        await WaitForImagesAsync(app, 10);
        CollectionAssert.AreNotEqual(first, GetPixels(Width, Height), "The cube does not turn.");

        _display.Size = new SurfaceSize(200, 320);
        await WaitAsync(app, () => _display.Surface!.Shown?.Description is { Width: 200, Height: 320 });
        GetPixels(200, 320);
        await app.Process.StopAsync(default);
        Assert.AreEqual(0, (await app.WaitForExitAsync()).ExitCode, app.ReadMessages());
        Assert.AreEqual("", _display.Faults);
    }

    [TestMethod]
    [DataRow("Escape")]
    [DataRow("CloseRequested")]
    [DataRow("Stopping")]
    public async Task End_IsNormal(string reason)
    {
        using var machine = new SandboxMachine();
        await using SandboxedService app = await StartAsync(machine);
        await WaitForImagesAsync(app, 2);

        // Another app is in front: no image is shown anymore, and the cube waits.
        _display.IsAutomatic = false;
        await WaitAsync(app, () => _display.Surface!.Waiting.Count == 2);
        if (reason == "Escape") _display.Surface!.Send(new SurfaceEvent(Key: new KeyEvent(KeyNames.Escape, 1, IsDown: true, IsRepeat: false, KeyModifiers.None, null)));
        else if (reason == "CloseRequested") _display.Surface!.Send(new SurfaceEvent(CloseRequested: true));
        else await app.Process.StopAsync(default);
        Assert.AreEqual(0, (await app.WaitForExitAsync()).ExitCode, app.ReadMessages());
        Assert.AreEqual("", _display.Faults);
    }

    [TestMethod]
    public async Task DisplayThatStartsAgain_ShowsTheCubeAgain()
    {
        using var machine = new SandboxMachine();
        await using SandboxedService app = await StartAsync(machine);
        for (int i = 0; i < 5; i++)
        {
            await WaitForImagesAsync(app, 3);
            await _display.RestartAsync();
        }
        await WaitForImagesAsync(app, 3);
        GetPixels(Width, Height);
        Assert.AreEqual("", _display.Faults);
    }

    private async Task<SandboxedService> StartAsync(SandboxMachine machine)
    {
        _display.Size = new SurfaceSize(Width, Height);
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, ServiceManifest.FileName)));
        SandboxedService app = machine.Spawn(manifest, new ServiceRule { Id = manifest.Id, Uid = 912, Devices = ["gpu:write"], Contracts = ["melody.display"], Limits = new() { MemoryMiB = 512 } });
        app.Provide<IDisplay>("melody.display", _display, maxAttachments: 16);
        await app.StartAsync();
        return app;
    }

    private Task WaitForImagesAsync(SandboxedService app, int count) => WaitAsync(app, () => _display.Surface?.ShownCount >= count);

    /// <summary>Waits for the display, or for the end of the app, which then says why.</summary>
    private async Task WaitAsync(SandboxedService app, Func<bool> condition)
    {
        Task reached = _display.WaitForAsync(condition);
        Task<ProcessExitStatus> ended = app.WaitForExitAsync();
        if (await Task.WhenAny(reached, ended) == ended && !ended.IsFaulted) Assert.Fail($"The app has ended with {await ended}: {app.ReadMessages()}");
        await reached;
    }

    /// <summary>Gets the pixels on the screen, after a look at what must be there: the background in the corners, and the cube in the middle.</summary>
    private uint[] GetPixels(int width, int height)
    {
        uint[] pixels;
        lock (_display.Gate) pixels = _display.Surface!.Shown!.Pixels;
        Assert.HasCount(width * height, pixels);
        foreach (int corner in new[] { 0, width - 1, (height - 1) * width, height * width - 1 }) Assert.AreEqual(Background, pixels[corner], $"{pixels[corner]:X6}");
        Assert.AreNotEqual(Background, pixels[height / 2 * width + width / 2]);
        Assert.IsGreaterThan(20, pixels.Distinct().Count(), "A cube with light has many colors.");
        return pixels;
    }
}
