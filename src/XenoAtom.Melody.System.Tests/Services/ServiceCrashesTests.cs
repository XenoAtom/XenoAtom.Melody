// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What System does for the crashes: it tells the kernel where the dumps go, and gives the crash service what only System can see.</summary>
[TestClass]
public class ServiceCrashesTests
{
    private const int SigAbrt = 6, SigKill = 9;
    private const string App = "test.app";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Service_GetsEverythingThatHappenedBefore(bool isReal)
    {
        await using var machine = new Machine(isReal);
        machine.Files.Left.AddRange([new("core.5", CrashFile.CoreDump, 5), new("5.json", CrashFile.RuntimeReport, 5)]);
        await machine.EndAsync(7, SigAbrt, hasReport: true);
        await machine.EndAsync(8, SigAbrt, hasReport: false);
        await machine.ConfirmBootAsync();
        await machine.StartServiceAsync();
        await machine.UntilAsync(() => machine.Calls.Count == 6);

        CollectionAssert.AreEqual(new[]
        {
            "CoreDump melody.system 5",
            "RuntimeReport melody.system 5",
            "RuntimeReport test.app 7",
            "exit test.app 7 6",
            "exit test.app 8 6",
            "confirmed",
        }, machine.Calls);
        await machine.UntilIdleAsync();
        Assert.IsEmpty(machine.Files.Left, "The service has them.");

        // Later, only what is new.
        await machine.EndAsync(9, SigAbrt, hasReport: true);
        await machine.UntilAsync(() => machine.Calls.Count == 8);
        Assert.AreEqual("exit test.app 9 6", machine.Calls[^1]);
        await machine.UntilIdleAsync();
        await machine.CrashServiceAsync();
        await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(ServiceCrashes.CrashService));
        await machine.Harness.AdvanceAsync(ServiceCrashes.RetryDelay);
        Assert.HasCount(8, machine.Calls);
    }

    [TestMethod]
    public async Task ProcessThatDidNotCrash_IsNoReport()
    {
        await using var machine = new Machine();
        await machine.StartServiceAsync();
        await machine.EndAsync(1, signal: null, hasReport: true);
        await machine.EndAsync(2, SigKill, hasReport: false);

        // It was killed because it had hung, but it could still tell where.
        await machine.EndAsync(3, SigKill, hasReport: true);
        await machine.UntilAsync(() => machine.Calls.Count > 0);
        await machine.UntilIdleAsync();
        CollectionAssert.AreEqual(new[] { "RuntimeReport test.app 3" }, machine.Calls);
    }

    [TestMethod]
    public async Task Kernel_SendsTheDumpsOnlyWhileTheServiceIsReady()
    {
        await using var machine = new Machine();
        machine.Files.WaitingCount = 2;
        await machine.StartServiceAsync();
        CollectionAssert.AreEqual(new[] { "socket" }, machine.Files.Journal);

        // The processes that wait are for the next one.
        await machine.CrashServiceAsync();
        CollectionAssert.AreEqual(new[] { "socket", "files" }, machine.Files.Journal);
        await machine.Harness.AdvanceAsync(1);
        CollectionAssert.AreEqual(new[] { "socket", "files", "socket" }, machine.Files.Journal);

        // There is no next one. A process that has crashed a moment before the change comes a little later.
        machine.Files.Journal.Clear();
        await machine.StopServiceAsync();
        CollectionAssert.AreEqual(new[] { "files", "release" }, machine.Files.Journal);
        await machine.Harness.AdvanceAsync(5);
        CollectionAssert.AreEqual(new[] { "files", "release", "release" }, machine.Files.Journal);
        await machine.StartServiceAsync();
        Assert.AreEqual("socket", machine.Files.Journal[^1]);
    }

    [TestMethod]
    public async Task ServiceThatFailsTooOften_LetsTheProcessesGo()
    {
        await using var machine = new Machine();
        await machine.StartServiceAsync();
        for (int i = 1; i < 5; i++)
        {
            await machine.CrashServiceAsync();
            Assert.AreEqual("files", machine.Files.Journal[^1], "The next process can still receive them.");
            await machine.Harness.AdvanceAsync(10);
            Assert.AreEqual("socket", machine.Files.Journal[^1]);
        }

        await machine.CrashServiceAsync();
        Assert.AreEqual(ServiceState.Failed, await machine.Harness.GetStateAsync(ServiceCrashes.CrashService));
        await machine.Harness.AdvanceAsync(5);
        CollectionAssert.AreEqual(new[] { "files", "release", "release" }, machine.Files.Journal.ToArray()[^3..]);
    }

    [TestMethod]
    public async Task ServiceThatHangsAtItsStart_LetsTheProcessesGo()
    {
        await using var machine = new Machine();
        await machine.StartServiceAsync();
        machine.Harness.Launcher.Prepare = static process => process.OnStart = FakeProcess.Never;
        await machine.CrashServiceAsync();
        machine.Files.Journal.Clear();
        await machine.Harness.AdvanceAsync(ServiceCrashes.ReceiverDelay - TimeSpan.FromSeconds(1));
        Assert.AreEqual(ServiceState.Starting, await machine.Harness.GetStateAsync(ServiceCrashes.CrashService));
        Assert.IsEmpty(machine.Files.Journal, "It may still get ready.");

        // It is given up only after five such starts, and they cannot wait so long.
        await machine.Harness.AdvanceAsync(1);
        CollectionAssert.AreEqual(new[] { "release" }, machine.Files.Journal);

        // Nothing comes later: since the end of the last process that was ready, the kernel writes files.
        await machine.Harness.AdvanceAsync(50);
        Assert.IsGreaterThan(2, machine.Harness.Launcher.Count(ServiceCrashes.CrashService));
        CollectionAssert.AreEqual(new[] { "release" }, machine.Files.Journal);
        machine.Harness.Launcher.Prepare = null;
        await machine.Harness.AdvanceAsync(50);
        CollectionAssert.AreEqual(new[] { "release", "socket" }, machine.Files.Journal);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task KernelThatRefuses_IsNoReasonToStop(bool alsoFiles)
    {
        await using var machine = new Machine();
        machine.Files.Refusal = new UnauthorizedAccessException("no");
        await machine.StartServiceAsync();
        await machine.EndAsync(1, SigAbrt, hasReport: false);
        await machine.UntilAsync(() => machine.Calls.Count == 1);
        if (!alsoFiles) machine.Files.Refusal = null;
        await machine.CrashServiceAsync();
        await machine.Harness.AdvanceAsync(1);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(ServiceCrashes.CrashService));
        await machine.StopServiceAsync();
    }

    [TestMethod]
    public async Task ServiceThatCannotStore_GetsEverythingAgain()
    {
        await using var machine = new Machine();
        machine.Files.Left.Add(new("core.5", CrashFile.CoreDump, 5));
        machine.Refusal = new(JsonRpcErrorCodes.Unavailable, "The disk is full.");
        await machine.EndAsync(7, SigAbrt, hasReport: true);
        await machine.ConfirmBootAsync();
        await machine.StartServiceAsync();
        await machine.UntilAsync(() => machine.Calls.Count == 1);
        await machine.UntilWaitingAsync();
        await machine.Harness.AdvanceAsync(ServiceCrashes.RetryDelay);
        await machine.UntilAsync(() => machine.Calls.Count == 2);
        await machine.UntilWaitingAsync();
        Assert.HasCount(1, machine.Files.Left);
        Assert.AreEqual(2, await machine.RunAsync(() => machine.Crashes.Count));

        machine.Refusal = null;
        await machine.Harness.AdvanceAsync(ServiceCrashes.RetryDelay);
        await machine.UntilAsync(() => machine.Calls.Count == 6);
        CollectionAssert.AreEqual(new[] { "CoreDump melody.system 5", "RuntimeReport test.app 7", "exit test.app 7 6", "confirmed" }, machine.Calls[2..]);
        await machine.UntilIdleAsync();
        Assert.IsEmpty(machine.Files.Left);
    }

    [TestMethod]
    [DataRow(JsonRpcErrorCodes.Exhausted)]
    [DataRow(JsonRpcErrorCodes.InvalidParams)]
    public async Task CrashThatIsRefused_DoesNotStopTheOthers(int code)
    {
        await using var machine = new Machine();
        machine.Files.Left.Add(new("core.5", CrashFile.CoreDump, 5));
        machine.Files.Left.Add(new("gone", CrashFile.CoreDump, 6));
        machine.Refusal = new(code, "Not this one.");
        machine.RefusedProcess = 5;
        await machine.EndAsync(7, SigAbrt, hasReport: false);
        await machine.StartServiceAsync();
        await machine.UntilAsync(() => machine.Calls.Count == 2);
        CollectionAssert.AreEqual(new[] { "CoreDump melody.system 5", "exit test.app 7 6" }, machine.Calls);
        await machine.UntilIdleAsync();
        Assert.AreEqual("gone", machine.Files.Left.Single().Path);
    }

    [TestMethod]
    [DataRow("find")]
    [DataRow("open")]
    [DataRow("open-linux")]
    public async Task EarlierCrash_ThatCannotBeRead_StaysAndHoldsUpNothing(string operation)
    {
        using var logs = new TestLog();
        await using var machine = new Machine();
        machine.Files.Left.Add(new("core.5", CrashFile.CoreDump, 5));
        machine.Files.ReadFailure = operation == "open-linux"
            ? new LinuxException(LinuxError.IOError, "open crash")
            : new IOException("The disk cannot be read now.");
        machine.Files.FailFind = operation == "find";
        await machine.EndAsync(7, SigAbrt, hasReport: false);
        await machine.ConfirmBootAsync();

        await machine.StartServiceAsync();
        await machine.UntilAsync(() => machine.Calls.Count == 2);
        await machine.UntilIdleAsync();

        CollectionAssert.AreEqual(new[] { "exit test.app 7 6", "confirmed" }, machine.Calls);
        Assert.HasCount(1, machine.Files.Left, "The next System may be able to read it.");
        Assert.ContainsSingle(entry => entry.Message.Contains("cannot be read", StringComparison.Ordinal), logs.Entries);
    }

    [TestMethod]
    public async Task CrashThatEndsTheService_IsNotGivenToEachProcess()
    {
        await using var machine = new Machine();
        machine.Files.Left.Add(new("core.5", CrashFile.CoreDump, 5));
        machine.BeforeAnswer = new TaskCompletionSource().Task;
        await machine.StartServiceAsync();
        for (int i = 1; i <= ServiceCrashes.MaxReceivers; i++)
        {
            await machine.UntilAsync(() => machine.Calls.Count == i);
            await machine.CrashServiceAsync();
            if (i == ServiceCrashes.MaxReceivers) machine.BeforeAnswer = Task.CompletedTask;
            await machine.EndAsync(10 + i, SigAbrt, hasReport: false);
            await machine.Harness.AdvanceAsync(5);
        }

        await machine.UntilAsync(() => machine.Calls.Count == 2 * ServiceCrashes.MaxReceivers);
        CollectionAssert.AreEqual(new[] { "exit test.app 11 6", "exit test.app 12 6", "exit test.app 13 6" }, machine.Calls[ServiceCrashes.MaxReceivers..]);
        await machine.UntilIdleAsync();
        Assert.HasCount(1, machine.Files.Left, "The next boot can have a better service.");
    }

    [TestMethod]
    public async Task ServiceThatDoesNotRun_DoesNotFillTheMemory()
    {
        await using var machine = new Machine();
        machine.Files.Left.Add(new("core.5", CrashFile.CoreDump, 5));
        int before = machine.Sockets.OpenCount!.Value;
        for (int i = 0; i < ServiceCrashes.MaxEnded + 3; i++) await machine.EndAsync(100 + i, SigAbrt, hasReport: true);
        Assert.AreEqual(ServiceCrashes.MaxEnded, await machine.RunAsync(() => machine.Crashes.Count));
        Assert.AreEqual(before + ServiceCrashes.MaxEnded, machine.Sockets.OpenCount, "The folders.");
        await machine.StartServiceAsync();
        await machine.UntilAsync(() => machine.Calls.Count == 1 + 2 * ServiceCrashes.MaxEnded);
        Assert.AreEqual("CoreDump melody.system 5", machine.Calls[0]);
        Assert.AreEqual("RuntimeReport test.app 103", machine.Calls[1]);
        await machine.UntilIdleAsync();
    }

    [TestMethod]
    public async Task ImageWithoutTheService_ChangesNothing()
    {
        await using var machine = new Machine(hasCrashService: false);
        machine.Files.Left.Add(new("core.5", CrashFile.CoreDump, 5));
        int before = machine.Sockets.OpenCount!.Value;
        await machine.EndAsync(7, SigAbrt, hasReport: true);
        await machine.ConfirmBootAsync();
        await machine.Harness.AdvanceAsync(ServiceCrashes.RetryDelay);
        Assert.AreEqual(before, machine.Sockets.OpenCount);
        Assert.IsEmpty(machine.Files.Journal);
        Assert.HasCount(1, machine.Files.Left);
    }

    // The end of the rescue mode ends the machine too, and what the kernel keeps would count again at the next start.
    // The last service crashes while all of them stop, and PID 1 has just learnt that the boot works.
    [TestMethod]
    [DataRow("answers")]
    [DataRow("hangs")]
    [DataRow("refuses")]
    public async Task EndOfAllServices_WaitsUntilTheCrashServiceHasEverything(string how)
    {
        await using var machine = new Machine();
        await machine.StartServiceAsync();
        var answer = new TaskCompletionSource();
        machine.BeforeAnswer = answer.Task;
        await machine.EndAsync(7, SigAbrt, hasReport: true);
        await machine.ConfirmBootAsync();
        Task stopped = await machine.Harness.RunAsync(static manager => manager.StopAllAsync([], keepsLog: false, CancellationToken.None));
        await machine.UntilAsync(() => machine.Calls.Count == 1);
        Assert.AreEqual(ServiceState.Ready, await machine.Harness.GetStateAsync(ServiceCrashes.CrashService));
        CollectionAssert.AreEqual(new[] { "launch melody.crash" }, machine.Harness.Launcher.Journal);

        // A disk that is full does not get better, so nobody waits for the next attempt.
        if (how == "refuses") machine.Refusal = new(JsonRpcErrorCodes.Unavailable, "The disk is full.");
        if (how == "hangs") await machine.Harness.AdvanceAsync(8);
        else answer.SetResult();
        await stopped.WaitAsync(ManagerHarness.Timeout);
        CollectionAssert.AreEqual(how == "answers" ? new[] { "RuntimeReport test.app 7", "exit test.app 7 6", "confirmed" } : ["RuntimeReport test.app 7"], machine.Calls);
        CollectionAssert.AreEqual(new[] { "launch melody.crash", how == "hangs" ? "kill melody.crash" : "stop melody.crash" }, machine.Harness.Launcher.Journal);
    }

    /// <summary>The real manager, broker and crashes. The crash service, the kernel and the disk are played.</summary>
    private sealed class Machine : ServiceMachine<ICrash>, ICrash
    {
        internal Machine(bool isReal = false, bool hasCrashService = true) : base(isReal, hasCrashService, new() { ["read"] = PermissionLevel.Sensitive, ["system"] = PermissionLevel.Restricted })
        {
            Files = new FakeFiles(Sockets);
            Crashes = new ServiceCrashes(Plan, Harness.Manager, new SystemClient(Harness.Manager, Broker, Sockets, Harness.Time), Files, Harness.Time);
        }

        internal ServiceCrashes Crashes { get; }

        internal FakeFiles Files { get; }

        /// <summary>Gets what System has told the service.</summary>
        internal List<string> Calls { get; } = [];

        internal Task BeforeAnswer { get; set; } = Task.CompletedTask;

        /// <summary>Gets or sets the answer to each call, or only to those for <see cref="RefusedProcess"/>.</summary>
        internal JsonRpcException? Refusal { get; set; }

        internal int? RefusedProcess { get; set; }

        /// <summary>Does what the launcher does.</summary>
        internal Task EndAsync(int processId, int? signal, bool hasReport) => RunAsync(() =>
        {
            OwnedFd folder = Sockets.CreateOther();
            if (hasReport) Files.Reports.Add(folder);
            Crashes.Add(App, processId, new ServiceExit(signal is null ? 0 : null, signal), folder);
        });

        internal Task ConfirmBootAsync() => RunAsync(Crashes.ConfirmBoot);

        /// <summary>Waits until System has given everything to the service and has closed its connection.</summary>
        internal Task UntilIdleAsync() => UntilAsync(() => Crashes.Count == 0 && OpenConnections == 0);

        /// <summary>Waits until System has seen the answer, and waits for the next attempt.</summary>
        internal Task UntilWaitingAsync() => UntilAsync(() => OpenConnections == 0);

        public Task AddFileAsync(CrashFile kind, string component, int processId, OwnedFd file, CancellationToken cancellationToken)
        {
            using (file) return AnswerAsync($"{kind} {component} {processId}", processId, cancellationToken);
        }

        public Task AddExitAsync(string component, int processId, int signal, DateTimeOffset time, CancellationToken cancellationToken) =>
            AnswerAsync($"exit {component} {processId} {signal}", processId, cancellationToken);

        public Task BootConfirmedAsync(CancellationToken cancellationToken) => AnswerAsync("confirmed", 0, cancellationToken);

        public Task<CrashInfo[]> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public IAsyncEnumerable<string> ReadReportAsync(string id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public IAsyncEnumerable<CrashInfo[]> WatchAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        protected override void CloseSystem() => Crashes.Dispose();

        private async Task AnswerAsync(string call, int processId, CancellationToken cancellationToken)
        {
            Calls.Add(call);
            await BeforeAnswer.WaitAsync(cancellationToken);
            if (Refusal is { } refusal && (RefusedProcess ?? processId) == processId) throw new JsonRpcException(refusal.Code, refusal.Message);
        }
    }

    private sealed class FakeFiles(TestSockets sockets) : CrashFiles
    {
        /// <summary>Gets what an earlier System has left.</summary>
        internal List<SystemCrashFile> Left { get; } = [];

        /// <summary>Gets the folders with a report.</summary>
        internal List<OwnedFd> Reports { get; } = [];

        internal List<string> Journal { get; } = [];

        internal Exception? Refusal { get; set; }

        internal Exception? ReadFailure { get; set; }

        internal bool FailFind { get; set; }

        internal int WaitingCount { get; set; }

        internal override void UseSocket() => Do("socket");

        internal override void UseFiles() => Do("files");

        internal override int ReleaseWaiting()
        {
            Journal.Add("release");
            (int count, WaitingCount) = (WaitingCount, 0);
            return count;
        }

        internal override IReadOnlyList<SystemCrashFile> Find() => FailFind && ReadFailure is { } failure ? throw failure : [.. Left];

        internal override OwnedFd Open(SystemCrashFile file) => ReadFailure is { } failure ? throw failure :
            file.Path == "gone" ? throw new LinuxException(LinuxError.NoSuchFileOrDirectory, "open") : sockets.CreateOther();

        internal override void Delete(SystemCrashFile file) => Left.Remove(file);

        internal override OwnedFd? OpenReport(OwnedFd folder) => Reports.Remove(folder) ? sockets.CreateOther() : null;

        private void Do(string what)
        {
            if (Refusal is { } refusal) throw refusal;
            Journal.Add(what);
        }
    }
}
