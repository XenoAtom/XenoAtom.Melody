// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Probe;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The screen, the keys and the apps of the image.
/// </summary>
[TestClass]
public sealed partial class DisplayTests : VmTest
{
    private const string Dashboard = "melody.dashboard";
    private const string Demo = "melody.demo";
    private const string Display = "melody.display";
    private const string Input = "melody.input";
    private const string TestApp = "test.probe";

    [TestMethod]
    public async Task The_dashboard_is_an_app()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await StartAsync(new VmOptions { Disk = disk });
        await WaitForFrontAsync(vm, Dashboard);
        ServiceStatus[] all = await vm.Open<IServices>().ListAsync();
        foreach (string service in (string[])[Display, Input, Dashboard]) Assert.AreEqual((ServiceState.Ready, 0), (Find(all, service).State, Find(all, service).Restarts), service);
        Assert.AreEqual(ServiceState.Stopped, Find(all, Demo).State);

        // The dashboard can change between the two pictures, but only then.
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        VmScreenshot screen = await RetryAsync("the same picture from QEMU and from the display", async cancellationToken =>
        {
            ProbePicture? captured = await granted.CaptureAsync(null, cancellationToken);
            VmScreenshot seen = await vm.ScreenshotAsync();
            return (seen.Picture == captured, seen);
        });
        Assert.IsGreaterThan(5, screen.ColorCount);

        // The virtual card says so itself. Loading Vulkan to find it out took 0.9 s and 40 MiB.
        List<LogEntry> log = await ReadAsync(vm.Open<ILog>(), new LogQuery(Level: LogLevel.Info, Component: Display));
        foreach (LogEntry entry in log) TestContext.WriteLine($"{entry.Uptime.TotalSeconds:0.000} {entry.Text}");
        Assert.ContainsSingle(static entry => entry.Text.Contains("The virtual machine has no GPU with Vulkan", StringComparison.Ordinal), log);

        // Nothing changes on the screen, so nobody works.
        IDisplay display = vm.Open<IDisplay>();
        string[] services = [Display, Input, Dashboard, "melody.system"];
        await RetryAsync("a second without a new picture", async cancellationToken => (await display.WaitUntilQuietAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), cancellationToken), 0));
        // In the first seconds .NET still compiles again what was often used.
        Dictionary<string, Usage> early = await ReadUsageAsync(vm, services);
        foreach (string service in services) TestContext.WriteLine($"After {early[service].Uptime.TotalSeconds:0.0} s: {early[service].Text}");
        TimeSpan uptime = early[Display].Uptime, calm = TimeSpan.FromSeconds(20);
        if (uptime < calm) await Task.Delay(calm - uptime, TestContext.CancellationToken);
        Dictionary<string, Usage> before = await ReadUsageAsync(vm, services);
        await Task.Delay(TimeSpan.FromSeconds(10), TestContext.CancellationToken);
        Dictionary<string, Usage> after = await ReadUsageAsync(vm, services);
        foreach (string service in services)
        {
            TestContext.WriteLine($"{service}: {GetPercent(service):0.00} % of a processor while nothing changes. {after[service].Text}");
        }
        foreach (string service in (string[])[Display, "melody.system"]) Assert.IsLessThan(1, GetPercent(service), after[service].Text);

        double GetPercent(string service) => 100 * (after[service].ProcessorTime - before[service].ProcessorTime) / (after[service].Uptime - before[service].Uptime);
    }

    [TestMethod]
    public async Task An_app_draws_with_Vulkan_and_is_not_started_again()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await StartAsync(new VmOptions { Disk = disk });
        IServices services = vm.Open<IServices>();
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        await WaitForFrontAsync(vm, Dashboard);

        await services.StartAsync(Demo);
        SurfaceInfo surface = await WaitForFrontAsync(vm, Demo);
        ProbePicture? first = await granted.CaptureAsync(null);
        await RetryAsync("another picture", async cancellationToken => (await granted.CaptureAsync(null, cancellationToken) != first, first));
        ProbePicture ofSurface = (await granted.CaptureAsync(surface.Id))!;
        Assert.AreEqual((surface.Width, surface.Height), (ofSurface.Width, ofSurface.Height));
        Assert.IsNull(await granted.CaptureAsync(surface.Id + 1000));
        Assert.IsGreaterThan(10, (await vm.ScreenshotAsync()).ColorCount);
        surface = await WaitForFrontAsync(vm, Demo);
        await Task.Delay(TimeSpan.FromSeconds(3), TestContext.CancellationToken); // For the figures.
        SurfaceInfo later = await WaitForFrontAsync(vm, Demo);
        double perSecond = (later.ShownImages - surface.ShownImages) / (later.LastShown - surface.LastShown)!.Value.TotalSeconds;
        TestContext.WriteLine($"The display says {perSecond:0.0} images in a second. {later.Way}");
        Assert.IsTrue(perSecond is > 1 and < 80, "The screen has 75 Hz.");
        TestContext.WriteLine((await ReadUsageAsync(vm, Demo))[Demo].Text);

        // It ends itself, so nobody wants it back.
        await vm.PressKeysAsync("esc");
        await WaitForStateAsync(services, Demo, ServiceState.Stopped);
        Assert.IsNull((await services.ExplainAsync(Demo)).LastFailure);
        LogEntry shown = await RetryAsync("the figures of the demo", async cancellationToken =>
        {
            List<LogEntry> entries = await ReadAsync(vm.Open<ILog>(), new LogQuery(Component: Demo));
            foreach (LogEntry entry in entries) TestContext.WriteLine(entry.Text);
            LogEntry? found = entries.Find(static entry => entry.Text.StartsWith("The screen has shown ", StringComparison.Ordinal));
            return (found is not null, found!);
        });
        Assert.IsGreaterThan(10, int.Parse(shown.Text.Split(' ')[4], CultureInfo.InvariantCulture));
        await WaitForFrontAsync(vm, Dashboard);

        // A crash is shown, but the user starts an app again, not System.
        await services.StartAsync(Demo);
        await WaitForFrontAsync(vm, Demo);
        await SendSignalAsync(vm, Demo, "kill");
        await WaitForStateAsync(services, Demo, ServiceState.Stopped);
        Assert.Contains("SIGKILL", (await services.ExplainAsync(Demo)).LastFailure!);

        // The dashboard is part of the target, so it comes back.
        int processId = (await GetStatusAsync(services, Dashboard)).ProcessId!.Value;
        await SendSignalAsync(vm, Dashboard, "kill");
        await RetryAsync("another process of the dashboard", async cancellationToken =>
        {
            ServiceStatus status = await GetStatusAsync(services, Dashboard, cancellationToken);
            return (status.State == ServiceState.Ready && status.ProcessId != processId, status);
        });
        await WaitForFrontAsync(vm, Dashboard);
        Assert.AreEqual(0, (await GetStatusAsync(services, Display)).Restarts);
    }

    [TestMethod]
    public async Task Only_the_surface_in_front_gets_the_keys()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await StartAsync(new VmOptions { Disk = disk });
        IServices services = vm.Open<IServices>();
        IInput input = vm.Open<IInput>();
        IProbe probe = vm.Open<IProbe>();
        await WaitForFrontAsync(vm, Dashboard);

        await probe.ShowAsync(0xFF8000);
        SurfaceInfo surface = await WaitForFrontAsync(vm, TestApp);
        Assert.AreEqual("Probe", surface.Title);
        Assert.AreEqual(1, (await vm.ScreenshotAsync()).ColorCount);
        var events = new List<SurfaceEvent>();
        await vm.PressKeysAsync("shift", "a");
        await WaitForKeyAsync("A", "A");
        await input.TypeTextAsync("b");
        await WaitForKeyAsync("B", "b");
        await input.MovePointerAsync(0.5, 0.25);
        await RetryAsync("the pointer", async cancellationToken =>
        {
            events.AddRange(await probe.GetEventsAsync(cancellationToken));
            return (events.Exists(e => e.Pointer is { } pointer && Math.Abs(pointer.X - surface.Width / 2.0) <= 1 && Math.Abs(pointer.Y - surface.Height / 4.0) <= 1), events.Count);
        });

        // What is typed in another app is a secret, and so is its picture.
        Assert.AreEqual($"refused: {JsonRpcErrorCodes.Denied}: melody.display/capture", await probe.TryAsync("capture"));
        await services.StartAsync(Demo);
        await WaitForFrontAsync(vm, Demo);
        await vm.PressKeysAsync("c");
        await input.TypeTextAsync("secret");
        await SwitchToAsync(vm, TestApp);
        await input.TypeTextAsync("d");
        await WaitForKeyAsync("D", "d");
        CollectionAssert.AreEqual(new[] { "A", "b", "d" }, events.Where(static e => e.Key is { IsDown: true, Text: not null }).Select(static e => e.Key!.Text).ToArray());
        CollectionAssert.AreEqual(new bool?[] { true, false, true }, events.Where(static e => e.HasFocus is not null).Select(static e => e.HasFocus).ToArray());
        Assert.IsFalse(events.Exists(static e => e.Key is { Key: KeyNames.Tab }));

        await SwitchToAsync(vm, Demo);
        await vm.PressKeysAsync("alt", "f4");
        await WaitForStateAsync(services, Demo, ServiceState.Stopped);
        Assert.IsNull((await services.ExplainAsync(Demo)).LastFailure);

        // An app that has shown something and hides it is not on the list any more.
        await probe.HideAsync();
        await WaitForFrontAsync(vm, Dashboard);
        Assert.IsFalse((await vm.Open<IDisplay>().ListSurfacesAsync()).Any(static info => info.App == TestApp));

        Task WaitForKeyAsync(string key, string text) => RetryAsync($"the key {key}", async cancellationToken =>
        {
            events.AddRange(await probe.GetEventsAsync(cancellationToken));
            return (events.Exists(e => e.Key is { IsDown: true } down && down.Key == key && down.Text == text), string.Join(", ", events));
        });
    }

    [TestMethod]
    [DataRow(null, DisplayName = "The card shows the cursor of an app")]
    [DataRow("VGA", DisplayName = "The CPU draws the cursor of an app")]
    public async Task An_app_chooses_the_cursor(string? vgaCard)
    {
        if (vgaCard is not null && VmRun.Architecture != TargetArchitecture.X64) Assert.Inconclusive("Needs the card VGA of a PC. A machine for Arm has 'ramfb' instead, with which nobody has tried this test.");
        using var disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await StartAsync(new VmOptions { Disk = disk, VgaCard = vgaCard, HasVnc = true });
        IInput input = vm.Open<IInput>();
        IProbe probe = vm.Open<IProbe>();
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        await WaitForFrontAsync(vm, Dashboard);
        const uint color = 0x204060;
        await probe.ShowAsync((int)color);
        SurfaceInfo surface = await WaitForFrontAsync(vm, TestApp);

        // Each pixel is another one, and the hotspot is not in the middle. At the corners, a part of the cursor is outside.
        const int width = 24, height = 16, hotspotX = 20, hotspotY = 3;
        uint[] pixels = [.. Enumerable.Range(0, width * height).Select(static i => (i % width + i / width) % 5 == 0 ? 0 : 0xFF000080 | (uint)(i % width * 10) << 16 | (uint)(i / width * 15) << 8)];
        ProbePicture plain = Draw(null);
        await probe.SetCursorImageAsync(new CursorImage(width, height, hotspotX, hotspotY, MemoryMarshal.AsBytes<uint>(pixels).ToArray()));
        foreach ((double x, double y) in new[] { (0, 0), (1, 1), (0.5, 0.25) }) await ExpectAsync(Draw(await MoveAsync(x, y)));

        // The host gets the picture of the card, which is always this large, and shows the hotspot at its own mouse.
        if (vgaCard is null)
        {
            uint[] ofCard = new uint[64 * 64];
            for (int y = 0; y < height; y++) pixels.AsSpan(y * width, width).CopyTo(ofCard.AsSpan(y * 64));
            await RetryAsync("the cursor of the card", async _ =>
            {
                QemuCursor cursor = await vm.ReadCursorAsync();
                return ((cursor.Width, cursor.Height, cursor.HotspotX, cursor.HotspotY) == (64, 64, hotspotX, hotspotY) && cursor.Pixels.SequenceEqual(ofCard), cursor);
            });
        }

        // The next display has the cursor of the app again, at the same place, although nobody moves the mouse.
        ProbePicture last = Draw(await MoveAsync(0.3, 0.7));
        await ExpectAsync(last);
        ServiceStatus before = await GetStatusAsync(vm.Open<IServices>(), Display);
        await SendSignalAsync(vm, Display, "kill");
        await RetryAsync("another process of the display", async cancellationToken =>
        {
            ServiceStatus status = await GetStatusAsync(vm.Open<IServices>(), Display, cancellationToken);
            return (status.State == ServiceState.Ready && status.ProcessId != before.ProcessId, status);
        });
        await WaitForFrontAsync(vm, TestApp);
        await ExpectAsync(last);
        ProbePicture own = Draw(await MoveAsync(0.25, 0.5));
        await ExpectAsync(own);

        var shapes = new HashSet<ProbePicture> { plain, own };
        foreach (CursorShape shape in (CursorShape[])[CursorShape.Hand, CursorShape.Cross, CursorShape.Arrow])
        {
            await probe.SetCursorAsync(shape);
            ProbePicture shown = await RetryAsync($"the cursor {shape}", async cancellationToken =>
            {
                ProbePicture? captured = await granted.CaptureAsync(null, cancellationToken);
                return (captured is not null && shapes.Add(captured), captured!);
            });
            await ExpectAsync(shown);
        }
        await probe.SetCursorAsync(CursorShape.Hidden);
        await ExpectAsync(plain);

        async Task<PointerEvent> MoveAsync(double x, double y)
        {
            await input.MovePointerAsync(x, y);
            return await RetryAsync("the pointer", async cancellationToken =>
            {
                PointerEvent? last = (await probe.GetEventsAsync(cancellationToken)).LastOrDefault(static e => e.Pointer is not null)?.Pointer;
                return (last is not null && Math.Abs(last.X - x * surface.Width) <= 1 && Math.Abs(last.Y - y * surface.Height) <= 1, last!);
            });
        }

        // The picture of the display always has the cursor. That of QEMU only has it when the CPU has drawn it.
        Task ExpectAsync(ProbePicture expected) => RetryAsync("the cursor on the screen", async cancellationToken =>
        {
            ProbePicture? captured = await granted.CaptureAsync(null, cancellationToken);
            VmScreenshot seen = await vm.ScreenshotAsync();
            return (captured == expected && seen.Picture == (vgaCard is null ? plain : expected), (captured, seen));
        });

        ProbePicture Draw(PointerEvent? pointer)
        {
            var picture = new byte[surface.Width * surface.Height * 3];
            for (int i = 0; i < picture.Length; i += 3) Set(i, color);
            for (int i = 0; pointer is not null && i < pixels.Length; i++)
            {
                (int x, int y) = ((int)pointer.X - hotspotX + i % width, (int)pointer.Y - hotspotY + i / width);
                if (pixels[i] != 0 && x >= 0 && x < surface.Width && y >= 0 && y < surface.Height) Set((y * surface.Width + x) * 3, pixels[i]);
            }
            return new ProbePicture(surface.Width, surface.Height, Convert.ToHexString(SHA256.HashData(picture)));

            void Set(int offset, uint pixel) => (picture[offset], picture[offset + 1], picture[offset + 2]) = ((byte)(pixel >> 16), (byte)(pixel >> 8), (byte)pixel);
        }
    }

    [TestMethod]
    public async Task A_crash_of_the_display_is_only_a_pause()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await StartAsync(new VmOptions { Disk = disk });
        IServices services = vm.Open<IServices>();
        await services.StartAsync(Demo);
        await WaitForFrontAsync(vm, Demo);
        int demo = (await GetStatusAsync(services, Demo)).ProcessId!.Value;

        // After the fourth time in a row, the next start waits 800 ms, which is enough for two pictures on a PC that is not too busy.
        for (int attempt = 1; ; attempt++)
        {
            for (int crash = 1; crash <= 4; crash++)
            {
                int display = (await WaitForStateAsync(services, Display, ServiceState.Ready)).ProcessId!.Value;
                await SendSignalAsync(vm, Display, "kill");
                await RetryAsync("the end of the display", async cancellationToken =>
                {
                    ServiceStatus status = await GetStatusAsync(services, Display, cancellationToken);
                    return (status.ProcessId != display, status);
                });
            }

            ServiceStatus before = await GetStatusAsync(services, Display);
            VmScreenshot first = await vm.ScreenshotAsync(), second = await vm.ScreenshotAsync();
            ServiceStatus after = await GetStatusAsync(services, Display);
            // Not their times: System calculates them again for each answer, and they differ by less than a microsecond.
            if ((before.State, after.State) == (ServiceState.Backoff, ServiceState.Backoff) && after.Restarts == before.Restarts)
            {
                Assert.IsGreaterThan(10, first.ColorCount, "The old picture stays on the screen.");
                Assert.AreEqual(first.Picture, second.Picture);
                break;
            }
            Assert.IsLessThan(5, attempt, $"This PC is too busy to see the pause: {before}, then {after}.");
            await services.RestartAsync(Display); // By hand, so the crashes are forgotten.
        }

        // The demo goes on, with the same process, and gets the keys again.
        await WaitForFrontAsync(vm, Demo);
        IGrantedProbe granted = vm.Open<IGrantedProbe>();
        ProbePicture? picture = await granted.CaptureAsync(null);
        await RetryAsync("another picture of the demo", async cancellationToken => (await granted.CaptureAsync(null, cancellationToken) != picture, picture));
        Assert.AreEqual((demo, 0), ((await GetStatusAsync(services, Demo)).ProcessId, (await GetStatusAsync(services, Demo)).Restarts));
        Assert.AreEqual(0, (await GetStatusAsync(services, Dashboard)).Restarts);
        await vm.PressKeysAsync("esc");
        await WaitForStateAsync(services, Demo, ServiceState.Stopped);
        await WaitForFrontAsync(vm, Dashboard);

        // So is a new version of it from the PC.
        string changed = BuiltService.Copy("XenoAtom.Melody.DisplayService", "display");
        BuiltService.ChangeModuleId(Path.Combine(changed, "XenoAtom.Melody.DisplayService.dll"));
        ServiceStatus dashboard = await GetStatusAsync(services, Dashboard), old = await GetStatusAsync(services, Display);
        Task<DeploymentState> deployment = vm.Device.DeployAsync(changed);
        int pictures = 0;
        for (; !deployment.IsCompleted; pictures++) Assert.IsGreaterThan(5, (await vm.ScreenshotAsync()).ColorCount, "The screen went black.");
        DeploymentState state = await deployment;
        Assert.AreEqual(DeploymentResult.Done, state.Result, state.Error);
        await WaitForFrontAsync(vm, Dashboard);
        Assert.AreNotEqual(old.ProcessId, (await GetStatusAsync(services, Display)).ProcessId);
        Assert.AreEqual((dashboard.ProcessId, dashboard.Restarts), ((await GetStatusAsync(services, Dashboard)).ProcessId, (await GetStatusAsync(services, Dashboard)).Restarts));
        TestContext.WriteLine($"The new version was ready after {state.ReadyAfter?.TotalMilliseconds:0} ms. {pictures} pictures meanwhile.");

        foreach (LogEntry entry in await ReadAsync(vm.Open<ILog>(), new LogQuery(Level: LogLevel.Info, Component: Display))) TestContext.WriteLine($"{entry.Uptime.TotalSeconds:0.000} {entry.Level} {entry.Text}");
    }

    [TestMethod]
    public async Task A_machine_without_a_screen_is_fine()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using MelodyVm vm = await StartAsync(new VmOptions { Disk = disk, HasGraphicsCard = false });
        await vm.Console.WaitForAsync("Confirmed active generation");
        IServices services = vm.Open<IServices>();
        foreach (string service in (string[])[Display, Input, Dashboard]) await WaitForStateAsync(services, service, ServiceState.Ready);
        IDisplay display = vm.Open<IDisplay>();
        await foreach (ScreenInfo[] screens in display.WatchScreensAsync(TestContext.CancellationToken))
        {
            Assert.IsEmpty(screens);
            break;
        }
        Assert.IsNull(await vm.Open<IGrantedProbe>().CaptureAsync(null));
        Assert.AreEqual(0, (await GetStatusAsync(services, Display)).Restarts);

        // melody.input takes the keyboard for itself, so the kernel does not see these keys.
        await vm.PressKeysAsync("ctrl", "alt", "delete");
        await vm.Console.WaitForAsync("asks for: reboot.");
        await vm.Console.WaitForAsync("Confirmed active generation");
        string log = await vm.LogsAsync(-1);
        foreach (string text in (string[])["Somebody asks the machine to restart.", "ended normally"]) Assert.Contains(text, log);
    }

    private static async Task<MelodyVm> StartAsync(VmOptions options) => await MelodyVm.StartAsync(options with { Image = await VmImage.WithTestServices, KernelArguments = ["melody.test_crash=service-signals"] });

    private static ServiceStatus Find(ServiceStatus[] all, string service) => all.Single(status => status.Id == service);

    private Task<ServiceStatus> WaitForStateAsync(IServices services, string service, ServiceState state) => RetryAsync($"{service} to be {state}", async cancellationToken =>
    {
        ServiceStatus status = await GetStatusAsync(services, service, cancellationToken);
        return (status.State == state, status);
    });

    /// <summary>Presses <c>Alt+Tab</c> until an app is in front.</summary>
    private async Task SwitchToAsync(MelodyVm vm, string app)
    {
        IDisplay display = vm.Open<IDisplay>();
        SurfaceInfo[] surfaces = await display.ListSurfacesAsync();
        for (int press = 0; press < surfaces.Length; press++)
        {
            string front = (await display.ListSurfacesAsync())[0].App;
            if (front == app) break;
            await vm.PressKeysAsync("alt", "tab");
            await RetryAsync("another app in front", async cancellationToken => ((await display.ListSurfacesAsync(cancellationToken))[0].App != front, front));
        }
        await WaitForFrontAsync(vm, app);
    }

    private sealed record Usage(TimeSpan Uptime, TimeSpan ProcessorTime, string Text);

    /// <summary>Reads what services have used until now. System logs it.</summary>
    private async Task<Dictionary<string, Usage>> ReadUsageAsync(MelodyVm vm, params string[] services)
    {
        ILog log = vm.Open<ILog>();
        long last = (await ReadAsync(log, new LogQuery(Component: "melody.system"))).Select(static entry => entry.Id).DefaultIfEmpty(0).Max();
        foreach (string service in services) await SendSignalAsync(vm, service, "usage");
        return await RetryAsync("what the services have used", async _ =>
        {
            var usages = new Dictionary<string, Usage>();
            foreach (LogEntry entry in await ReadAsync(log, new LogQuery(Component: "melody.system")))
            {
                if (entry.Id > last && UsagePattern().Match(entry.Text) is { Success: true } match)
                    usages[match.Groups["service"].Value] = new Usage(entry.Uptime, TimeSpan.FromMilliseconds(double.Parse(match.Groups["time"].Value, CultureInfo.InvariantCulture)), entry.Text);
            }
            return (usages.Count == services.Length, usages);
        });
    }

    [GeneratedRegex(@"^(?<service>\S+) has used: (?<time>\d+) ms of processor time")]
    private static partial Regex UsagePattern();
}
