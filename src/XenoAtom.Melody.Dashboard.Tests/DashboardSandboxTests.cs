// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.Dashboard.Tests;

/// <summary>The app in its real sandbox, with what the image grants to it. It needs root on Melody's kernel.</summary>
[TestClass]
[DoNotParallelize] // The CPU time is measured.
public sealed class DashboardSandboxTests
{
    private readonly FakeDisplay _display = new() { IsAutomatic = true, Size = new SurfaceSize(Samples.Width, Samples.Height) };
    private readonly FakeServices _services = new();
    private readonly FakeLog _log = new();

    public required TestContext TestContext { get; init; }

    [TestMethod]
    public async Task Dashboard_ShowsTheMachine_AndDoesNothingWhileNothingChanges()
    {
        using var machine = new SandboxMachine();
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, ServiceManifest.FileName)));
        await using SandboxedService app = machine.Spawn(manifest, new ServiceRule
        {
            Id = manifest.Id, Uid = 911, Contracts = ["melody.display", "melody.services/control", "melody.log/read", "melody.network", "melody.time", "melody.machine"], Limits = new() { MemoryMiB = 128 },
        });
        app.Provide<IDisplay>("melody.display", _display, maxAttachments: 16);
        app.Provide<IServices>("melody.services", _services);
        app.Provide<ILog>("melody.log", _log, maxAttachments: 1);
        app.Provide<INetwork>("melody.network", new FakeNetwork(FakeNetwork.Card("10.0.2.2", "10.0.2.15/24")));
        app.Provide<ITime>("melody.time", new FakeTime());
        app.Provide<IMachine>("melody.machine", new FakeSystem());
        await app.StartAsync();

        _services.Send(Samples.Service("melody.log"));
        _log.Send(Samples.Message("Hello"));
        await _display.WaitForAsync(() => _display.Surface?.Shown?.Pixels.AsSpan().SequenceEqual(Samples.Draw(new()
        {
            Services = [Samples.Service("melody.log")], Messages = [Samples.Message("Hello")], Address = "10.0.2.15", Time = DateTimeOffset.UtcNow,
        })) is true, "the picture of the machine");

        // At first, .NET still compiles the hot methods, and longer on a busy PC. Once a minute, there is a new picture. In between, no thread of the app wakes up, so there is a second of rest soon.
        for (int second = 1; ; second++)
        {
            int count = GetPresentedCount();
            TimeSpan before = GetCpuTime(app);
            await Task.Delay(1000);
            TimeSpan used = GetCpuTime(app) - before;
            TestContext.WriteLine($"Second {second}: {used.TotalMilliseconds} ms of CPU time, after {before.TotalMilliseconds} ms.");
            if (GetPresentedCount() == count && used < TimeSpan.FromMilliseconds(1)) break;
            Assert.IsLessThan(30, second, "The app is never at rest.");
        }

        await app.Process.StopAsync(default);
        Assert.AreEqual(0, (await app.WaitForExitAsync()).ExitCode, app.ReadMessages());
        Assert.AreEqual("", _display.Faults);
    }

    private int GetPresentedCount()
    {
        lock (_display.Gate) return _display.Surface!.Presented.Count;
    }

    /// <summary>Gets the CPU time of all threads, which the group of the process counts in microseconds.</summary>
    private static TimeSpan GetCpuTime(SandboxedService app)
    {
        string group = File.ReadAllText($"/proc/{app.Supervised.Pid}/cgroup").Trim().Split("::")[1];
        string line = File.ReadLines($"/sys/fs/cgroup{group}/cpu.stat").Single(static line => line.StartsWith("usage_usec ", StringComparison.Ordinal));
        return TimeSpan.FromMicroseconds(long.Parse(line.AsSpan("usage_usec ".Length), CultureInfo.InvariantCulture));
    }
}
