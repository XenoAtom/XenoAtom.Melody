// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>What System does in the setup mode: it asks the storage service, and only allows it to lose data when a person has asked for that on the kernel command line.</summary>
[TestClass]
public sealed class SetupRunnerTests
{
    private const string Disk = "/dev/vda";
    private static readonly DiskInfo Blank = new(Disk, "QEMU", 1 << 30, IsReadOnly: false, IsBootDisk: false, DiskContent.Blank);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Disk_IsPrepared(bool isReal)
    {
        await using var machine = new Machine(isReal);
        Task<string?> run = machine.RunSetupAsync();
        await machine.UntilAsync(() => machine.Calls.Count == 1);
        machine.Report(PrepareSteps.Checking, 0);
        machine.Report(PrepareSteps.Formatting, 100);
        machine.Report(PrepareSteps.Done, 100);
        Assert.IsNull(await run.WaitAsync(ManagerHarness.Timeout));
        CollectionAssert.AreEqual(new[] { "/dev/vda" }, machine.Calls);
    }

    // The data of a disk is only lost when a person names this disk. All other rows are mistakes that somebody can make.
    [TestMethod]
    [DataRow("melody.install=/dev/vda melody.install_force=1", DiskContent.Other, true)]
    [DataRow("melody.install=/dev/vda melody.install_force=1", DiskContent.Blank, true)]
    [DataRow("melody.install=/dev/vda melody.install_force=1", DiskContent.Melody, false)]
    [DataRow("melody.install=/dev/vda melody.install_force=1", DiskContent.Damaged, false)]
    [DataRow("melody.install=/dev/vda melody.install_force=1", "new", false)]
    [DataRow("melody.install=/dev/vda melody.install_force=0", DiskContent.Other, false)]
    [DataRow("melody.install=/dev/vda", DiskContent.Other, false)]
    [DataRow("melody.install=auto melody.install_force=1", DiskContent.Other, false)]
    [DataRow("melody.install=/dev/vdb melody.install_force=1", DiskContent.Other, false)]
    [DataRow("melody.install=/dev/vda1 melody.install_force=1", DiskContent.Other, false)]
    [DataRow("melody.install=/dev/VDA melody.install_force=1", DiskContent.Other, false)]
    [DataRow("melody.install_force=1", DiskContent.Other, false)]
    [DataRow("melody.root=/dev/vda melody.install_force=1", DiskContent.Other, false)]
    public async Task Data_IsLostOnlyWhenAPersonNamesTheDisk(string commandLine, string content, bool expected)
    {
        await using var machine = new Machine { Found = Blank with { Content = content } };
        machine.Report(PrepareSteps.Done, 100);
        Assert.IsNull(await machine.RunSetupAsync(commandLine).WaitAsync(ManagerHarness.Timeout));
        CollectionAssert.AreEqual(new[] { expected ? "/dev/vda, erases" : "/dev/vda" }, machine.Calls);
    }

    [TestMethod]
    [DataRow("", DiskContent.Other, false, true)]
    [DataRow("", DiskContent.Other, true, false)]
    [DataRow("", DiskContent.Melody, false, false)]
    [DataRow("", DiskContent.Damaged, false, false)]
    [DataRow("melody.install=/dev/vda melody.install_force=1", DiskContent.Other, false, false)]
    public async Task Refusal_SaysWhy_AndHowToAllowIt(string commandLine, string content, bool isReadOnly, bool hasHint)
    {
        await using var machine = new Machine { Found = Blank with { Content = content, IsReadOnly = isReadOnly }, Refusal = new(StorageErrorCodes.DiskProtected, "/dev/vda stays as it is: it has data.") };
        string? problem = await machine.RunSetupAsync(commandLine).WaitAsync(ManagerHarness.Timeout);
        Assert.StartsWith("/dev/vda stays as it is: it has data.", problem);
        Assert.AreEqual(hasHint, problem!.Contains("melody.install=/dev/vda melody.install_force=1", StringComparison.Ordinal));
        Assert.HasCount(1, machine.Calls);
    }

    [TestMethod]
    public async Task PreparationThatFails_IsNotRepeated()
    {
        await using var machine = new Machine { Refusal = new(StorageErrorCodes.PreparationFailed, "mke2fs: no space") };
        Assert.AreEqual("mke2fs: no space", await machine.RunSetupAsync().WaitAsync(ManagerHarness.Timeout));
        Assert.HasCount(1, machine.Calls);
    }

    [TestMethod]
    public async Task DiskThatIsGone_IsAReason()
    {
        await using var machine = new Machine { Found = Blank with { Path = "/dev/vdb" } };
        Assert.AreEqual("There is no such disk any more.", await machine.RunSetupAsync().WaitAsync(ManagerHarness.Timeout));
        Assert.IsEmpty(machine.Calls);
    }

    [TestMethod]
    public async Task StreamWithoutTheLastStep_IsNoSuccess()
    {
        await using var machine = new Machine { EndsEarly = true };
        machine.Report(PrepareSteps.Formatting, 100);
        Assert.AreEqual("The storage service has stopped before the last step.", await machine.RunSetupAsync().WaitAsync(ManagerHarness.Timeout));
    }

    // It crashed after it had begun, so the disk may not be blank any more. The permission of the first attempt still counts.
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ServiceThatEnds_BeginsAgain(bool erases)
    {
        await using var machine = new Machine { Found = Blank with { Content = DiskContent.Other } };
        Task<string?> run = machine.RunSetupAsync(erases ? "melody.install=/dev/vda melody.install_force=1" : "");
        for (int attempt = 1; attempt < SetupRunner.MaxTries; attempt++)
        {
            await machine.UntilAsync(() => machine.Calls.Count == attempt);
            machine.Found = Blank with { Content = DiskContent.Melody };
            await machine.CrashServiceAsync();
            await machine.UntilAsync(() => machine.OpenConnections == 0);
            await machine.AdvanceUntilAsync(() => machine.Calls.Count == attempt + 1);
        }
        machine.Report(PrepareSteps.Done, 100);
        Assert.IsNull(await run.WaitAsync(ManagerHarness.Timeout));
        Assert.HasCount(SetupRunner.MaxTries, machine.Calls);
        Assert.IsTrue(machine.Calls.TrueForAll(call => call == (erases ? "/dev/vda, erases" : "/dev/vda")));
    }

    [TestMethod]
    public async Task ServiceThatAlwaysEnds_IsGivenUp()
    {
        await using var machine = new Machine();
        Task<string?> run = machine.RunSetupAsync();
        for (int attempt = 1; attempt <= SetupRunner.MaxTries; attempt++)
        {
            await machine.AdvanceUntilAsync(() => machine.Calls.Count == attempt);
            await machine.CrashServiceAsync();
        }
        Assert.IsNotNull(await run.WaitAsync(ManagerHarness.Timeout));
        Assert.HasCount(SetupRunner.MaxTries, machine.Calls);
    }

    [TestMethod]
    public async Task AnotherDiskWithTheSameName_IsNotPrepared()
    {
        await using var machine = new Machine { Found = Blank with { Content = DiskContent.Other } };
        Task<string?> run = machine.RunSetupAsync("melody.install=/dev/vda melody.install_force=1");
        await machine.UntilAsync(() => machine.Calls.Count == 1);
        machine.Found = machine.Found with { Bytes = 1 << 29 };
        await machine.CrashServiceAsync();
        await machine.AdvanceUntilAsync(() => run.IsCompleted);
        Assert.AreEqual("Another disk has its name now.", await run);
        Assert.HasCount(1, machine.Calls);
    }

    [TestMethod]
    public async Task PreparationThatHangs_Ends()
    {
        await using var machine = new Machine();
        Task<string?> run = machine.RunSetupAsync();
        await machine.UntilAsync(() => machine.Calls.Count == 1);
        for (int i = 0; i < 3; i++)
        {
            // Each progress gives it the whole time again.
            int seen = machine.Taken;
            machine.Report(PrepareSteps.Checking, i);
            await machine.UntilAsync(() => machine.Taken > seen);
            await machine.Harness.AdvanceAsync(SetupRunner.ProgressLimit - TimeSpan.FromMinutes(1));
            Assert.IsFalse(run.IsCompleted);
        }
        await machine.Harness.AdvanceAsync(SetupRunner.ProgressLimit);
        Assert.AreEqual("Nothing has happened for 10 minutes.", await run.WaitAsync(ManagerHarness.Timeout));
        await machine.UntilAsync(() => machine.IsCancelled);
    }

    [TestMethod]
    public async Task DiskPreparation_HoldsTheGateUntilItEnds()
    {
        await using var machine = new Machine();
        Task<string?> run = machine.RunSetupAsync();
        await machine.UntilAsync(() => machine.Calls.Count == 1);
        string? busy = await machine.Harness.RunAsync(_ => machine.Gate.Busy);
        machine.Report(PrepareSteps.Done, 100);
        Assert.IsNull(await run.WaitAsync(ManagerHarness.Timeout));
        Assert.IsNotNull(busy);
        Assert.IsNull(await machine.Harness.RunAsync(_ => machine.Gate.Busy));
        ChangeGate.Pass other = await machine.Harness.RunAsync(_ => machine.Gate.Enter("Another change runs.", 1));
        machine.Report(PrepareSteps.Done, 100);
        Assert.AreEqual("Another change runs.", await machine.RunSetupAsync().WaitAsync(ManagerHarness.Timeout));
        await machine.Harness.RunAsync(_ => other.Dispose());
        Assert.HasCount(1, machine.Calls);
    }

    [TestMethod]
    public async Task EndOfSystem_EndsThePreparation()
    {
        await using var machine = new Machine();
        using var stop = new CancellationTokenSource();
        Task<string?> run = machine.RunSetupAsync(cancellationToken: stop.Token);
        await machine.UntilAsync(() => machine.Calls.Count == 1);
        await stop.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => run.WaitAsync(ManagerHarness.Timeout));
        await machine.UntilAsync(() => machine.IsCancelled);
    }

    [TestMethod]
    public async Task ImageWithoutTheService_IsAReason()
    {
        await using var machine = new Machine(hasService: false);
        string? problem = await machine.RunSetupAsync().WaitAsync(ManagerHarness.Timeout);
        Assert.IsNotNull(problem);
        Assert.Contains("offers this contract", problem);
    }

    /// <summary>The real manager and broker. The storage service is played.</summary>
    private sealed class Machine(bool isReal = false, bool hasService = true) : ServiceMachine<IStorage>(isReal, hasService, new() { ["prepare"] = PermissionLevel.Restricted }), IStorage
    {
        private readonly Queue<PrepareProgress> _progress = new();
        private readonly SemaphoreSlim _hasProgress = new(0);

        /// <summary>Gets or sets the only disk.</summary>
        internal DiskInfo Found { get; set; } = Blank;

        internal JsonRpcException? Refusal { get; init; }

        internal bool EndsEarly { get; init; }

        /// <summary>Gets the disks that System wants to prepare.</summary>
        internal List<string> Calls { get; } = [];

        /// <summary>Gets how many times System has asked for progress.</summary>
        internal int Taken { get; private set; }

        internal bool IsCancelled { get; private set; }

        internal ChangeGate Gate => field ??= new ChangeGate(Harness.Manager.Loop);

        internal Task<string?> RunSetupAsync(string commandLine = "", CancellationToken cancellationToken = default) =>
            new SetupRunner(Harness.Manager, new SystemClient(Harness.Manager, Broker, Sockets, Harness.Time), BootConfig.Parse(commandLine), Harness.Time, Gate).RunAsync(Disk, cancellationToken);

        internal void Report(string step, int percent)
        {
            lock (_progress) _progress.Enqueue(new(step, percent));
            _hasProgress.Release();
        }

        /// <summary>Lets the time go on until something has happened, because the manager and System wait at the same time.</summary>
        internal async Task AdvanceUntilAsync(Func<bool> condition)
        {
            for (long end = Environment.TickCount64 + (long)ManagerHarness.Timeout.TotalMilliseconds; ; await Harness.AdvanceAsync(0.5))
            {
                for (int i = 0; i < 20; i++)
                {
                    if (condition()) return;
                    await Task.Delay(1);
                }
                Assert.IsLessThan(end, Environment.TickCount64, "It has not happened.");
            }
        }

        public Task<DiskInfo[]> ListDisksAsync(CancellationToken cancellationToken) => Task.FromResult(new[] { Found });

        public IAsyncEnumerable<DiskInfo[]> WatchDisksAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public async IAsyncEnumerable<PrepareProgress> PrepareDiskAsync(string disk, PrepareOptions options, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Calls.Add(options.EraseExisting ? $"{disk}, erases" : disk);
            if (Refusal is not null) throw new JsonRpcException(Refusal.Code, Refusal.Message);
            while (true)
            {
                Taken++;
                if (EndsEarly && Taken > 1) yield break;
                try
                {
                    await _hasProgress.WaitAsync(cancellationToken);
                }
                finally
                {
                    IsCancelled = cancellationToken.IsCancellationRequested;
                }
                PrepareProgress next;
                lock (_progress) next = _progress.Dequeue();
                yield return next;
            }
        }

        protected override void CloseSystem()
        {
        }
    }
}
