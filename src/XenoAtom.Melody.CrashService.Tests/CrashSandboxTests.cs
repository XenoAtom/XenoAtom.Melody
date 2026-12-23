// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.CrashService.Tests;

/// <summary>The service in its real sandbox, with crashes that Melody's kernel sends to it.</summary>
[TestClass]
[DoNotParallelize]
public sealed class CrashSandboxTests
{
    private const int SigAbrt = 6, SigSegv = 11;
    private const string Pstore = "/sys/fs/pstore";

    private static readonly Guid s_boot = Guid.NewGuid();
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    private readonly string _reports = Directory.CreateTempSubdirectory("melody-crash-files-").FullName;

    public required TestContext TestContext { get; init; }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_reports, recursive: true);

    [TestMethod]
    public async Task ACrash_IsReportedWithItsComponentAndBothStacks()
    {
        using var machine = new SandboxMachine();
        await using SandboxedService service = Spawn(machine);
        await service.StartAsync();
        ICrash crash = await OpenAsync(service);
        using var pattern = new CorePattern();

        using (var process = new CrashingProcess("melody/system/sample.native", _reports, "native"))
        {
            (int code, TimeSpan time) = await process.WaitForExitAsync();
            Assert.AreEqual(128 + SigSegv, code);
            TestContext.WriteLine($"A process that crashed in native code lived {time.TotalMilliseconds:0} ms.");

            // The process has waited for its report.
            CrashInfo info = (await crash.ListAsync()).Single();
            Assert.AreEqual((s_boot, "sample.native", process.Id, "SIGSEGV"), (info.Boot, info.Component, info.ProcessId, info.Signal));
            string text = await ReadAsync(crash, info.Id);
            StringAssert.Contains(text, "generation  gen-7\n");
            StringAssert.Contains(text, "/XenoAtom.Melody.CrashService.Te");
            StringAssert.Contains(text, "libcoreclr.so");
            Assert.IsGreaterThan(2, int.Parse(text.Split('\n').Single(static line => line.StartsWith("threads ", StringComparison.Ordinal))[12..]));

            // On x64, .NET crashes again in its own reporter there, and leaves an empty file with another name (dotnet/runtime#139803). When this fails, .NET has corrected it: then a native crash
            // has both parts, also in doc/01-design/02-boot-and-self-hosting.md.
            string[] reports = Directory.GetFiles(_reports, "*.crashreport.json", SearchOption.AllDirectories);
            Assert.HasCount(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 1 : 0, reports);
            foreach (string report in reports) File.Delete(report);
        }

        using (var process = new CrashingProcess("melody-last/sample.last-3", _reports, "exception"))
        {
            (int code, TimeSpan time) = await process.WaitForExitAsync();
            Assert.AreEqual(128 + SigAbrt, code);
            TestContext.WriteLine($"A process with an exception lived {time.TotalMilliseconds:0} ms.");
            await AddReportAsync(crash, "sample.last", process.Id);
            CrashInfo[] crashes = await crash.ListAsync();
            Assert.HasCount(2, crashes);
            Assert.AreEqual((s_boot, "sample.last", process.Id, "SIGABRT", "System.InvalidOperationException", "Program.<Main>$"),
                (crashes[0].Boot, crashes[0].Component, crashes[0].ProcessId, crashes[0].Signal, crashes[0].Exception, crashes[0].Method));
            string text = await ReadAsync(crash, crashes[0].Id);
            StringAssert.StartsWith(text, ".NET crash report\n");
            StringAssert.Contains(text, "\nMelody crash report\n");
        }

        // Nobody gave this group its name.
        using (var process = new CrashingProcess("other/sample.demo", null, "native"))
        {
            await process.WaitForExitAsync();
            Assert.AreEqual("unknown", (await crash.ListAsync())[0].Component);
        }

        await service.Process.StopAsync(default);
        Assert.AreEqual(0, (await service.WaitForExitAsync()).ExitCode);
    }

    [TestMethod]
    public async Task ACrashDuringARestart_WaitsForTheNextProcess()
    {
        using var machine = new SandboxMachine();
        await using SandboxedService first = Spawn(machine);
        await first.StartAsync();
        using var pattern = new CorePattern();
        first.Supervised.KillGroup();
        await first.WaitForExitAsync();

        using var process = new CrashingProcess("melody/system/sample.demo", null, "native");
        await Task.Delay(1500);
        Assert.IsFalse(process.HasEnded, "It waits in the queue of the socket.");
        await using SandboxedService next = Spawn(machine);
        long start = Stopwatch.GetTimestamp();
        await next.StartAsync();
        Assert.AreEqual(128 + SigSegv, (await process.WaitForExitAsync()).Code);
        TestContext.WriteLine($"The process ended {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms after the start of the next service.");
        CrashInfo info = (await (await OpenAsync(next)).ListAsync()).Single();
        Assert.AreEqual(("sample.demo", process.Id), (info.Component, info.ProcessId));
    }

    [TestMethod]
    public async Task ACrashOfTheService_EndsItAtOnce_AndHoldsNobody()
    {
        using var machine = new SandboxMachine();
        await using SandboxedService service = Spawn(machine);
        await service.StartAsync();
        using var pattern = new CorePattern();
        long start = Stopwatch.GetTimestamp();
        Shell($"kill -SEGV {service.Supervised.Pid}; sleep 0.3; kill -SEGV {service.Supervised.Pid}"); // .NET goes on after the first signal of another process.
        XenoAtom.Melody.Linux.Process.ProcessExitStatus status = await service.WaitForExitAsync();
        TimeSpan time = Stopwatch.GetElapsedTime(start);
        TestContext.WriteLine($"The service ended {time.TotalMilliseconds:0} ms after the signal: {status}.");
        Assert.AreNotEqual(0, status.ExitCode);
        Assert.IsLessThan(TimeSpan.FromSeconds(3), time);

        await using SandboxedService next = Spawn(machine);
        await next.StartAsync();
        using var process = new CrashingProcess("melody/system/sample.demo", null, "native");
        await process.WaitForExitAsync();
        Assert.AreEqual(process.Id, (await (await OpenAsync(next)).ListAsync()).Single().ProcessId);
    }

    [TestMethod]
    public async Task ACrashOfTheService_LeavesTheReportOfDotNet()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
        string state = Directory.CreateDirectory(Path.Combine(_reports, "state")).FullName;
        await using var process = new ServiceProcess(Path.Combine(AppContext.BaseDirectory, "XenoAtom.Melody.CrashService.dll"), [$"{CrashMachine.BootIdVariable}={s_boot}", .. CrashingProcess.GetReportVariables(_reports)]);
        await process.StartAsync("melody.crash", [], stateDirectory: state);

        // As System ends a service that does not answer. The first signal makes .NET write the report, and the second one ends the process.
        Shell($"kill -ABRT {process.Id}");
        long start = Stopwatch.GetTimestamp();
        while (Directory.GetFiles(_reports, "*.crashreport.json", SearchOption.AllDirectories).Length == 0)
        {
            Assert.IsLessThan(s_timeout, Stopwatch.GetElapsedTime(start));
            await Task.Delay(20);
        }

        TestContext.WriteLine($"The report was there {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms after the signal.");
        Shell($"kill -ABRT {process.Id}");
        Assert.AreEqual(128 + SigAbrt, await process.WaitForExitAsync());
        RuntimeReport report = RuntimeReport.Parse(File.ReadAllBytes(FindReport()));
        Assert.IsNull(report.Incomplete);
        Assert.AreEqual("SIGABRT", report.Signal);
    }

    [TestMethod]
    public async Task ACrashOfSystem_IsReceivedByItsChild()
    {
        using var machine = new SandboxMachine();
        await using (SandboxedService service = Spawn(machine)) await service.StartAsync(); // The socket of this process exists now.
        const string Socket = CoreDumpSocket.SocketPath, Hidden = Socket + ".test";
        string root = Path.Combine(_reports, "root");
        File.Move(Socket, Hidden);
        string? state = null;
        try
        {
            using var pattern = new CorePattern();
            using var system = new CrashingProcess("melody/melody.system-0a1b2c3d", _reports, "system", root, s_boot.ToString());
            (int code, TimeSpan time) = await system.WaitForExitAsync();
            Assert.AreEqual(128 + SigAbrt, code);
            TestContext.WriteLine($"The parent of the service lived {time.TotalMilliseconds:0} ms.");
            state = File.ReadAllText(root);

            var store = new CrashStore($"{state}/melody.crash");
            store.Synchronize();
            CrashInfo info = store.Crashes.Value.Single();
            Assert.AreEqual((s_boot, "melody.system", system.Id, "SIGABRT"), (info.Boot, info.Component, info.ProcessId, info.Signal));
            RuntimeReport report = RuntimeReport.Parse(File.ReadAllBytes(FindReport()));
            Assert.AreEqual("System.InvalidOperationException", report.Exception);
        }
        finally
        {
            File.Move(Hidden, Socket, overwrite: true);
            if (state is null && File.Exists(root)) state = File.ReadAllText(root);
            if (state is not null) RemoveMachine(state);
        }
    }

    [TestMethod]
    public async Task CrashesOfTheKernel_AreErasedAfterTheBootIsConfirmed()
    {
        using var machine = new SandboxMachine();
        Assert.AreEqual("", Shell($"mount -t tmpfs -o mode=750 tmpfs {Pstore}"));
        try
        {
            File.WriteAllText($"{Pstore}/dmesg-efi_pstore-1", "Panic#1 Part1\n<0>[    1.0] Kernel panic - not syncing: the test\n");
            Shell($"chmod 444 {Pstore}/dmesg-efi_pstore-1");
            await using SandboxedService service = Spawn(machine);
            await service.StartAsync();
            ICrash crash = await OpenAsync(service);
            CrashInfo info = (await crash.ListAsync()).Single();
            Assert.AreEqual(("kernel", "panic"), (info.Component, info.Signal));
            StringAssert.Contains(await ReadAsync(crash, info.Id), "cause       Kernel panic - not syncing: the test\n");
            Assert.HasCount(1, Directory.GetFiles(Pstore));
            await crash.BootConfirmedAsync();
            Assert.IsEmpty(Directory.GetFiles(Pstore));
            Assert.AreEqual(info, (await crash.ListAsync()).Single());
        }
        finally
        {
            Shell($"umount {Pstore}");
        }
    }

    [TestMethod]
    public async Task AnEarlyDump_IsReadFromItsFile()
    {
        using var machine = new SandboxMachine();
        await using SandboxedService service = Spawn(machine);
        await service.StartAsync();
        ICrash crash = await OpenAsync(service);

        // Without the service, the kernel writes a file.
        string previous = File.ReadAllText("/proc/sys/kernel/core_pattern").TrimEnd('\n'), core = Path.Combine(_reports, "core");
        File.WriteAllText("/proc/sys/kernel/core_pattern", core + ".%p");
        CrashingProcess process;
        try
        {
            process = new CrashingProcess("melody/system/sample.early", null, "native");
            await process.WaitForExitAsync();
        }
        finally
        {
            File.WriteAllText("/proc/sys/kernel/core_pattern", previous);
        }

        using (process)
        {
            await AddAsync(crash, CrashFile.CoreDump, "sample.early", process.Id, $"{core}.{process.Id}");
            CrashInfo info = (await crash.ListAsync()).Single();
            Assert.AreEqual((s_boot, "sample.early", process.Id, "SIGSEGV"), (info.Boot, info.Component, info.ProcessId, info.Signal));
            StringAssert.Contains(await ReadAsync(crash, info.Id), "libcoreclr.so");
        }
    }

    /// <summary>Runs in the process that plays System: it starts the service, and crashes.</summary>
    internal static async Task RunSystemAsync(string rootFile, string boot)
    {
        var machine = new SandboxMachine();
        File.WriteAllText(rootFile, machine.StateRoot);
        SandboxedService service = Spawn(machine, boot);
        await service.StartAsync();
        throw new InvalidOperationException("the test");
    }

    private static SandboxedService Spawn(SandboxMachine machine, string? boot = null)
    {
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "service.json")));
        var rule = new ServiceRule { Id = "melody.crash", Uid = 902, KernelRights = [KernelRight.ReceiveCrashDumps, KernelRight.ReadKernelCrashes] };
        return machine.Spawn(manifest, rule, new() { [CrashMachine.BootIdVariable] = boot ?? s_boot.ToString(), [CrashMachine.GenerationVariable] = "gen-7" });
    }

    private static Task<ICrash> OpenAsync(SandboxedService service) => service.OpenAsync<ICrash>("melody.crash", ["melody.crash/read", "melody.crash/system"], maxAttachments: 1);

    private string FindReport() => Directory.GetFiles(_reports, "*.crashreport.json", SearchOption.AllDirectories).Single();

    private async Task AddReportAsync(ICrash crash, string component, int processId)
    {
        string path = FindReport();
        TestContext.WriteLine($".NET wrote {new FileInfo(path).Length} bytes.");
        await AddAsync(crash, CrashFile.RuntimeReport, component, processId, path);
        File.Delete(path);
    }

    private static async Task AddAsync(ICrash crash, CrashFile kind, string component, int processId, string path)
    {
        using OwnedFd file = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError("open a crash file");
        await crash.AddFileAsync(kind, component, processId, file).WaitAsync(s_timeout);
    }

    private static async Task<string> ReadAsync(ICrash crash, string id)
    {
        using var cancellation = new CancellationTokenSource(s_timeout);
        var text = new StringBuilder();
        await foreach (string part in crash.ReadReportAsync(id, cancellation.Token)) text.Append(part);
        return text.ToString();
    }

    /// <summary>Removes what the process that played System could not remove.</summary>
    private static void RemoveMachine(string state)
    {
        string parent = Environment.GetEnvironmentVariable("MELODY_TEST_CGROUP_ROOT")!;
        foreach (string group in new[] { $"{parent}{state}", $"{parent}/last-{state[1..]}" })
        {
            if (!Directory.Exists(group)) continue;
            new CgroupManager(group).KillAndRemoveAllCgroups();
            Directory.Delete(group);
        }

        if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
    }

    private static string Shell(string command)
    {
        var start = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($"({command}) 2>&1");
        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd().TrimEnd('\n');
        process.WaitForExit();
        return output;
    }
}
