// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class SystemReporterTests
{
    private readonly List<string> _sent = [];
    private readonly List<SystemEnd> _ends = [];
    private readonly TaskCompletionSource _canBeReady = new();
    private ManagerHarness _harness = null!;
    private SystemReporter _reporter = null!;
    private bool _isFull;

    [TestMethod]
    public async Task Alive_IsSaidEvery5Seconds_FromTheStart()
    {
        await using ManagerHarness harness = await StartAsync();
        Assert.AreEqual("0 alive", Sent);
        await harness.AdvanceAsync(12);
        Assert.AreEqual("0 alive, 5 alive, 10 alive", Sent);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Ready_ComesWhenHostAndRequiredServicesHaveWorkedForAWhile(bool isHostFirst)
    {
        await using ManagerHarness harness = await StartAsync(startSeconds: isHostFirst ? 7 : 0);
        if (!isHostFirst) await harness.AdvanceAsync(7);
        await harness.RunAsync(_ => _reporter.SetHostReady());
        await harness.AdvanceAsync(isHostFirst ? 36.9 : 29.9);
        Assert.DoesNotContain("ready", Sent);
        Assert.IsFalse(_reporter.IsReadySent);

        await harness.AdvanceAsync(0.2);
        Assert.Contains("37 ready os-1", Sent);
        Assert.IsTrue(_reporter.IsReadySent);

        // Only once, also when something fails later.
        await harness.ProcessAsync("a", static process => process.End(exitCode: 3));
        await harness.AdvanceAsync(100);
        Assert.AreEqual(1, _sent.Count(static message => message.Contains("ready", StringComparison.Ordinal)));
        Assert.IsEmpty(_ends);
    }

    [TestMethod]
    public async Task CrashOfARequiredService_StartsTheTimeAgain()
    {
        await using ManagerHarness harness = await StartAsync();
        await harness.RunAsync(_ => _reporter.SetHostReady());
        await harness.AdvanceAsync(20);
        await harness.ProcessAsync("a", static process => process.End(exitCode: 3));
        await harness.AdvanceAsync(29.9);
        Assert.DoesNotContain("ready", Sent);
        await harness.AdvanceAsync(1);
        Assert.Contains("50 ready os-1", Sent);
    }

    [TestMethod]
    public async Task OtherServices_DoNotCount()
    {
        await using ManagerHarness harness = await StartAsync();
        await harness.RunAsync(_ => _reporter.SetHostReady());
        for (int i = 0; i < 20 && await harness.GetStateAsync("b") != ServiceState.Failed; i++)
        {
            if (!harness.Launcher.Last("b").HasEnded) await harness.ProcessAsync("b", static process => process.End(exitCode: 3));
            await harness.AdvanceAsync(1);
        }
        Assert.AreEqual(ServiceState.Failed, await harness.GetStateAsync("b"));
        await harness.AdvanceAsync(30);
        Assert.Contains("30 ready os-1", Sent);
        Assert.IsEmpty(_ends);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RequiredServiceThatFailsForGood_EndsSystem(bool wasReady)
    {
        await using ManagerHarness harness = await StartAsync();
        await harness.RunAsync(_ => _reporter.SetHostReady());
        if (wasReady) await harness.AdvanceAsync(31);
        for (int i = 0; i < 20 && _ends.Count == 0; i++)
        {
            if (!harness.Launcher.Last("a").HasEnded) await harness.ProcessAsync("a", static process => process.End(exitCode: 3));
            await harness.AdvanceAsync(1);
        }
        CollectionAssert.AreEqual(new[] { SystemEnd.Failure }, _ends);
        await harness.AdvanceAsync(100);
        Assert.HasCount(1, _ends);
        Assert.AreEqual(wasReady, _reporter.IsReadySent);
        Assert.Contains(" alive", _sent[^1], "System still works, and stops the other services.");
    }

    [TestMethod]
    [DataRow(SystemEnd.PowerOff, true, true)]
    [DataRow(SystemEnd.Reboot, true, true)]
    [DataRow(SystemEnd.Restart, true, true)]
    [DataRow(SystemEnd.PowerOff, false, false)]
    [DataRow(SystemEnd.Stop, true, false)]
    [DataRow(SystemEnd.Failure, true, false)]
    public async Task OrderlyEnd_ConfirmsWhatWorks(SystemEnd end, bool isHostReady, bool isConfirmed)
    {
        await using ManagerHarness harness = await StartAsync();
        if (isHostReady) await harness.RunAsync(_ => _reporter.SetHostReady());
        await harness.AdvanceAsync(6);
        await harness.RunAsync(manager =>
        {
            _reporter.BeginEnd(end);
            _ = manager.StopAllAsync([], keepsLog: false, CancellationToken.None);
        });
        await harness.AdvanceAsync(60);
        if (!isHostReady) await harness.RunAsync(_ => _reporter.SetHostReady());
        Assert.AreEqual(isConfirmed, Sent.Contains("6 ready os-1", StringComparison.Ordinal));
        Assert.AreEqual(isConfirmed, _reporter.IsReadySent);
        Assert.IsEmpty(_ends);
        Assert.Contains("65 alive", Sent, "PID 1 must not abort a System that stops its services.");
    }

    [TestMethod]
    public async Task ReadyThatCannotBeSent_IsSentLater()
    {
        await using ManagerHarness harness = await StartAsync();
        await harness.RunAsync(_ => _reporter.SetHostReady());
        _isFull = true;
        await harness.AdvanceAsync(42);
        Assert.IsFalse(_reporter.IsReadySent);
        _isFull = false;
        await harness.AdvanceAsync(5);
        Assert.Contains("45 ready os-1", Sent);
    }

    [TestMethod]
    [DataRow(50)]
    [DataRow(10)]
    public async Task GenerationOnTrial_IsReadyOnlyWhenItMayBe(int seconds)
    {
        await using ManagerHarness harness = await StartAsync(canBeReady: false);
        await harness.RunAsync(_ => _reporter.SetHostReady());
        await harness.AdvanceAsync(seconds);
        Assert.DoesNotContain("ready", Sent);
        await harness.RunAsync(_ => _canBeReady.SetResult());
        await harness.AdvanceAsync(29);
        Assert.Contains($"{Math.Max(seconds, 30)} ready os-1", Sent);
    }

    [TestMethod]
    [DataRow(SystemEnd.Restart)]
    [DataRow(SystemEnd.Reboot)]
    [DataRow(SystemEnd.PowerOff)]
    public async Task GenerationOnTrial_IsNotConfirmedByAnOrderlyEnd(SystemEnd end)
    {
        await using ManagerHarness harness = await StartAsync(canBeReady: false);
        await harness.RunAsync(_ => _reporter.SetHostReady());
        await harness.AdvanceAsync(40);
        await harness.RunAsync(_ => _reporter.BeginEnd(end));
        await harness.AdvanceAsync(40);
        Assert.DoesNotContain("ready", Sent, "PID 1 would keep a generation that is being undone.");
    }

    private string Sent => string.Join(", ", _sent);

    /// <summary>Starts a target with the required service <c>a</c>, and with <c>b</c>, which it can do without.</summary>
    private async Task<ManagerHarness> StartAsync(double startSeconds = 0, bool canBeReady = true)
    {
        if (canBeReady) _canBeReady.SetResult();
        ServiceEntry[] services = [ManagerHarness.Service("a", start: ServiceStart.Boot), ManagerHarness.Service("b", start: ServiceStart.Boot)];
        _harness = new ManagerHarness(new BootPlan
        {
            DefaultTarget = "test",
            Targets = new() { ["test"] = new PlannedTarget { Services = ["a", "b"], Required = ["a"] } },
            Services = services,
        }, new FixedRandom(0.5));
        if (startSeconds > 0) _harness.Launcher.Prepare = process =>
        {
            if (process.Id == "a") process.OnStart = () => Task.Delay(TimeSpan.FromSeconds(startSeconds), _harness.Time);
        };
        TimeSpan start = _harness.Time.SinceBoot;
        await _harness.RunAsync(manager =>
        {
            _reporter = new SystemReporter(manager, message =>
            {
                if (!_isFull) _sent.Add($"{(_harness.Time.SinceBoot - start).TotalSeconds:0} {message.ToString()}");
                return !_isFull;
            }, "os-1", TimeSpan.FromSeconds(30), _canBeReady.Task, _ends.Add, _harness.Time);
            manager.StartTarget("test");
            _reporter.Start();
        });
        return _harness;
    }
}
