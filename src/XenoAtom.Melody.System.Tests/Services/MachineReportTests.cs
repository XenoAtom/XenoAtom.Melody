// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>When System writes a report for a person, and what it says without the services. The boot test A_machine_without_a_driver_says_so reads a whole one.</summary>
[TestClass]
public sealed class MachineReportTests
{
    [TestMethod]
    public async Task MachineWithoutAPc_WritesItsReport()
    {
        await using var machine = new Machine();
        Task run = await machine.StartReportAsync();
        await machine.UntilAsync(() => machine.Watchers == 1);
        await machine.Harness.AdvanceAsync(Machine.Delay - TimeSpan.FromSeconds(1));
        Assert.IsEmpty(machine.Reports);
        await machine.AdvanceUntilAsync(() => run.IsCompleted);
        string report = machine.Reports.Single();
        Assert.StartsWith("Report of the machine 'lab-pc'\r\n====", report);
        Assert.MatchesRegex(@"\r\nMelody [^+\r]+, generation gen-1, Linux 7\.3\.10-0-lts\r\n", report);
        Assert.Contains("The normal system does not run: it has \u00e4 [2J problem\r\n", report, "The text of a person stays, and what controls a terminal does not.");
        Assert.Contains("melody.devlink  Ready\r\n", report);
        // This machine has nobody for the other parts. That is no reason to write nothing.
        Assert.Contains("Network\r\n-------\r\n\r\nNot available: ", report);
        Assert.Contains("Hardware\r\n--------\r\n\r\nNot available: ", report);
        Assert.IsFalse(report.Replace("\r\n", "").Any(char.IsControl));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task MachineWithAPc_WritesNothing(bool isLate)
    {
        await using var machine = new Machine();
        if (!isLate) machine.Sessions.Value = [Machine.Pc];
        Task run = await machine.StartReportAsync();
        if (isLate)
        {
            await machine.UntilAsync(() => machine.Watchers == 1);
            await machine.Harness.AdvanceAsync(Machine.Delay / 2);
            machine.Sessions.Value = [Machine.Pc];
        }
        await machine.UntilAsync(() => run.IsCompleted);
        Assert.IsEmpty(machine.Reports);
    }

    [TestMethod]
    public async Task ServiceThatEnds_IsAskedAgain()
    {
        await using var machine = new Machine();
        Task run = await machine.StartReportAsync();
        await machine.UntilAsync(() => machine.Watchers == 1);
        machine.Sessions.Value = [];
        await machine.CrashServiceAsync();
        await machine.AdvanceUntilAsync(() => machine.Watchers == 2);
        machine.Sessions.Value = [Machine.Pc];
        await machine.UntilAsync(() => run.IsCompleted);
        Assert.IsEmpty(machine.Reports);
    }

    [TestMethod]
    public async Task StickThatCannotBeWritten_IsOnlyAMessage()
    {
        await using var machine = new Machine { WriteError = new IOException("The stick is full.") };
        Task run = await machine.StartReportAsync();
        await machine.UntilAsync(() => machine.Watchers == 1);
        await machine.Harness.AdvanceAsync(Machine.Delay);
        await machine.AdvanceUntilAsync(() => run.IsCompleted);
        await run;
    }

    [TestMethod]
    public void Network_SaysWhatIsMissing()
    {
        var card = new NetworkCard("eth0", "52:54:00:12:34:56", HasCable: true, ["192.168.1.50/24", "fe80::1/64"], "192.168.1.1", "dhcp", Problem: null);
        Assert.StartsWith("There is no network card that works.", MachineReport.FormatNetwork(new NetworkState(false, [], [], [])));
        Assert.StartsWith("No network card has a cable", MachineReport.FormatNetwork(new NetworkState(false, [card with { HasCable = false, Addresses = [] }], [], [])));
        Assert.StartsWith("No network card has an address.", MachineReport.FormatNetwork(new NetworkState(false, [card with { Addresses = [] }, card with { Name = "eth1", HasCable = false, Addresses = [] }], [], [])));
        Assert.AreEqual("""
            eth0 (52:54:00:12:34:56): has a cable
              address  192.168.1.50/24  (dhcp)
              address  fe80::1/64
              router   192.168.1.1
            eth1 (52:54:00:12:34:56): no cable
              problem  it is broken

            """.ReplaceLineEndings("\n"), MachineReport.FormatNetwork(new NetworkState(true, [card, new("eth1", card.HardwareAddress, false, [], null, null, "it is broken")], [], [])));
    }

    /// <summary>The real manager and broker, with a <c>melody.devlink</c> of the test, and no other service that the report asks.</summary>
    private sealed class Machine() : ServiceMachine<IDevlink>(isReal: false, hasService: true, new() { ["files"] = PermissionLevel.Restricted, ["pair"] = PermissionLevel.Restricted }), IDevlink
    {
        internal static readonly TimeSpan Delay = TimeSpan.FromSeconds(60);

        internal static readonly DevlinkSession Pc = new("DESK", "192.168.1.2", DateTimeOffset.UnixEpoch);

        internal Watched<DevlinkSession[]> Sessions { get; } = new([]);

        /// <summary>Gets how many times System has asked.</summary>
        internal int Watchers { get; private set; }

        internal List<string> Reports { get; } = [];

        internal IOException? WriteError { get; init; }

        internal Task<Task> StartReportAsync() => RunAsync(() => new MachineReport(Harness.Manager, new SystemClient(Harness.Manager, Broker, Sockets, Harness.Time),
            new MachineService("lab-pc", zonesFolder: "", static _ => { }), new MachineReportHeader("gen-1", "7.3.10-0-lts", "it has \u00e4 \e[2J problem", Delay), Write, Harness.Time).RunAsync());

        internal async Task AdvanceUntilAsync(Func<bool> condition)
        {
            for (long end = Environment.TickCount64 + (long)ManagerHarness.Timeout.TotalMilliseconds; ; await Harness.AdvanceAsync(0.5))
            {
                for (int i = 0; i < 5; i++)
                {
                    if (condition()) return;
                    await Task.Delay(1);
                }
                Assert.IsLessThan(end, Environment.TickCount64, "It has not happened.");
            }
        }

        private bool Write(string report)
        {
            if (WriteError is not null) throw WriteError;
            Reports.Add(report);
            return true;
        }

        public async IAsyncEnumerable<DevlinkSession[]> WatchSessionsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Watchers++;
            await foreach (DevlinkSession[] sessions in Sessions.WatchAsync(cancellationToken)) yield return sessions;
        }

        public Task<DeviceInfo> GetDeviceAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<PairedPc[]> ListPcsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task AddPcAsync(string name, string key, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task RemovePcAsync(string name, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string[]> GetMissingFilesAsync(string[] hashes, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<OwnedFd> OpenFileAsync(string sha256, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<DeviceClaim> ClaimAsync(string owner, int minutes, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ReleaseAsync(string owner, CancellationToken cancellationToken) => throw new NotSupportedException();

        protected override void CloseSystem()
        {
        }
    }
}
