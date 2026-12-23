// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Extensions.Time.Testing;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.CrashService.Tests;

/// <summary>The service with its loop and its clients, and with files in place of the kernel, so that it also runs on Windows.</summary>
[TestClass]
public sealed class CrashServiceTests
{
    private static readonly Guid s_boot = Guid.NewGuid();
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private readonly string _root = Directory.CreateTempSubdirectory("melody-crash-service-").FullName;
    private readonly Dictionary<int, string> _files = [];

    private string State => Path.Combine(_root, "state");

    private string Pstore => Path.Combine(_root, "pstore");

    [TestInitialize]
    public void Initialize()
    {
        Directory.CreateDirectory(State);
        Directory.CreateDirectory(Pstore);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task TheFilesOfAProcess_BecomeOneReport_WhicheverComesFirst(bool isRuntimeFirst)
    {
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        (CrashFile, byte[])[] files = [(CrashFile.RuntimeReport, RuntimeReportTests.ReadSample("exception.json")), (CrashFile.CoreDump, CoreDumpBuilder.BuildCore(x64: true))];
        if (!isRuntimeFirst) Array.Reverse(files);
        foreach ((CrashFile kind, byte[] content) in files) await AddAsync(crash, kind, 14376, content);

        CrashInfo info = (await crash.ListAsync()).Single();
        Assert.AreEqual((s_boot, "sample.demo", 14376, "SIGSEGV", "System.InvalidOperationException", "Program.<Main>"), (info.Boot, info.Component, info.ProcessId, info.Signal, info.Exception, info.Method));
        string text = await ReadAsync(crash, info.Id);
        StringAssert.StartsWith(text, ".NET crash report\n");
        StringAssert.Contains(text, "  at Program.<Main> in crashy");
        StringAssert.Contains(text, "\n\nMelody crash report\n\ncomponent   sample.demo\ngeneration  gen-1\nprocess     dotnet, pid 14376, thread 130, uid 910\ncommand     /usr/dotnet/dotnet /demo/Demo.dll\n");
        StringAssert.Contains(text, "threads     2\n");
        StringAssert.Contains(text, "libtest.so+0x3234");
    }

    [TestMethod]
    public async Task AFileOfAnEarlierBoot_IsNotOfThisOne()
    {
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        DateTimeOffset before = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64) - TimeSpan.FromHours(1);
        await AddAsync(crash, CrashFile.CoreDump, 7, CoreDumpBuilder.BuildCore(x64: true), time: before);
        await AddAsync(crash, CrashFile.RuntimeReport, 7, "{}"u8.ToArray(), time: DateTimeOffset.UtcNow.AddDays(1));
        CrashInfo[] crashes = await crash.ListAsync();
        Assert.HasCount(2, crashes);
        Assert.AreEqual(Guid.Empty, crashes[1].Boot);
        Assert.IsLessThan(TimeSpan.FromMilliseconds(10), (crashes[1].Time - before).Duration());
        StringAssert.Contains(await ReadAsync(crash, crashes[1].Id), "generation  none\n");
        Assert.AreEqual(s_boot, crashes[0].Boot);
        Assert.IsLessThanOrEqualTo(DateTimeOffset.UtcNow, crashes[0].Time, "The process can set the time of its file, but not in the future.");
    }

    // Without a clock that keeps its time, the machine starts years ago, and melody.time corrects that a moment later.
    [TestMethod]
    public async Task ACrashFromBeforeTheClockWasSet_IsOfThisBoot()
    {
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        DateTimeOffset time = DateTimeOffset.UtcNow - TimeSpan.FromDays(3650);
        await AddAsync(crash, CrashFile.RuntimeReport, 7, RuntimeReportTests.ReadSample("exception.json"), time: time);
        await crash.AddExitAsync("sample.demo", 7, 6, time);
        await crash.AddExitAsync("sample.demo", 8, 6, time);
        CrashInfo[] crashes = await crash.ListAsync();
        CollectionAssert.AreEqual(new[] { (8, s_boot), (7, s_boot) }, crashes.Select(static info => (info.ProcessId, info.Boot)).ToArray());
        StringAssert.Contains(await ReadAsync(crash, crashes[0].Id), "generation  gen-1\n");
    }

    [TestMethod]
    public async Task ADamagedDump_StillGivesAReport()
    {
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        byte[] core = CoreDumpBuilder.BuildCore(x64: true);
        byte[][] files = [[], "hello"u8.ToArray(), core[..500], core[..^4500]];
        for (int i = 0; i < files.Length; i++)
        {
            await AddAsync(crash, CrashFile.CoreDump, 7 + i, files[i]);
            CrashInfo info = (await crash.ListAsync())[0];
            Assert.AreEqual(7 + i, info.ProcessId);
            Assert.AreEqual(i == 3 ? "SIGSEGV" : "unknown", info.Signal);
            StringAssert.Contains(await ReadAsync(crash, info.Id), "\nincomplete  ");
        }
    }

    [TestMethod]
    public async Task AProcessThatHasLeftNothing_StillGetsAReport()
    {
        string id;
        await using (TestMachine machine = await StartAsync())
        {
            ICrash crash = machine.Open<ICrash>();
            DateTimeOffset time = DateTimeOffset.UtcNow;
            await crash.AddExitAsync("melody.crash", 7, 11, time);
            CrashInfo info = (await crash.ListAsync()).Single();
            id = info.Id;
            Assert.AreEqual(("melody.crash", 7, "SIGSEGV", null, null), (info.Component, info.ProcessId, info.Signal, info.Exception, info.Method));
            Assert.AreNotEqual(Guid.Empty, info.Boot);
            string text = await ReadAsync(crash, id);
            StringAssert.Contains(text, "\nprocess     ?, pid 7, uid ?\nsignal      SIGSEGV (11)\n");
            StringAssert.Contains(text, "\nincomplete  the process has left no file, and nobody could receive its dump\n");

            // System tells it for each process that a signal has ended. The service knows most of them already.
            await AddAsync(crash, CrashFile.CoreDump, 9, CoreDumpBuilder.BuildCore(x64: true));
            await crash.AddExitAsync("sample.demo", 9, 11, DateTimeOffset.UtcNow);
            await crash.AddExitAsync("melody.crash", 7, 11, time);
            Assert.HasCount(2, await crash.ListAsync());
        }

        await using TestMachine next = await StartAsync();
        Assert.AreEqual("SIGSEGV", (await next.Open<ICrash>().ListAsync()).Single(crash => crash.Id == id).Signal);
    }

    [TestMethod]
    public async Task WrongCalls_Fail()
    {
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        foreach ((string component, int processId, int signal) in new[] { ("../x", 7, 11), ("sample.demo", 0, 11), ("sample.demo", 7, 0), ("sample.demo", 7, 65) })
            await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, () => crash.AddExitAsync(component, processId, signal, DateTimeOffset.UtcNow));
        Assert.IsEmpty(await crash.ListAsync());
        foreach (string component in new[] { "", "../x", "a/b", "a\nb", new string('a', 129) })
            await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, () => AddAsync(crash, CrashFile.RuntimeReport, 7, "{}"u8.ToArray(), component));
        foreach (int processId in new[] { 0, -1 }) await AssertFailsAsync(JsonRpcErrorCodes.InvalidParams, () => AddAsync(crash, CrashFile.RuntimeReport, processId, "{}"u8.ToArray()));
        await AddAsync(crash, CrashFile.RuntimeReport, 7, "{}"u8.ToArray());
        File.WriteAllText(Path.Combine(_root, "secret.txt"), "line\nsecret");
        foreach (string id in new[] { "", "../secret", "..\\secret", Path.Combine(_root, "secret"), "000001-sample.demo-7.txt", "000001-SAMPLE.demo-7", "\0" })
            await AssertFailsAsync(JsonRpcErrorCodes.NotFound, () => ReadAsync(crash, id));
        ICrash reader = machine.Open<ICrash>(["melody.crash/read"]);
        await AssertFailsAsync(JsonRpcErrorCodes.Denied, () => reader.BootConfirmedAsync());
        await AssertFailsAsync(JsonRpcErrorCodes.Denied, () => reader.AddExitAsync("sample.demo", 7, 11, DateTimeOffset.UtcNow));
        Assert.HasCount(1, await reader.ListAsync());
    }

    [TestMethod]
    public async Task AComponentThatKeepsCrashing_IsRefusedForAWhile()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using TestMachine machine = await StartAsync(time);
        ICrash crash = machine.Open<ICrash>();
        for (int i = 1; i <= 5; i++) await AddAsync(crash, CrashFile.RuntimeReport, i, "{}"u8.ToArray());
        await AssertFailsAsync(JsonRpcErrorCodes.Exhausted, () => AddAsync(crash, CrashFile.RuntimeReport, 6, "{}"u8.ToArray()));
        await AssertFailsAsync(JsonRpcErrorCodes.Exhausted, () => crash.AddExitAsync("sample.demo", 6, 11, time.GetUtcNow()));
        // The other part of a crash that has counted, and another component.
        await AddAsync(crash, CrashFile.CoreDump, 5, CoreDumpBuilder.BuildCore(x64: true));
        await AddAsync(crash, CrashFile.RuntimeReport, 6, "{}"u8.ToArray(), "sample.other");
        Assert.HasCount(6, await crash.ListAsync());
        time.Advance(TimeSpan.FromMinutes(1));
        await AddAsync(crash, CrashFile.RuntimeReport, 7, "{}"u8.ToArray());
    }

    [TestMethod]
    public async Task Reports_StayAfterARestart_AndTheirPartsHaveALimit()
    {
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        string json = """{"payload":{"threads":[{"crashed":"true","stack_frames":[""" + string.Join(',', Enumerable.Repeat("""{"method_name":"é😀\"<x>"}""", 5000)) + "]}]}}";
        await AddAsync(crash, CrashFile.RuntimeReport, 7, System.Text.Encoding.UTF8.GetBytes(json));
        CrashInfo info = (await crash.ListAsync()).Single();
        string text = await ReadAsync(crash, info.Id);
        Assert.IsGreaterThan(50_000, text.Length);
        Assert.IsFalse(text.Contains('\ufffd'), "No part ends in the middle of a character.");

        await machine.RestartAsync();
        Assert.AreEqual(info, (await crash.ListAsync()).Single());
        Assert.AreEqual(text, await ReadAsync(crash, info.Id));
    }

    [TestMethod]
    public async Task Watch_TellsOfEachChange()
    {
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        using var cancellation = new CancellationTokenSource(s_timeout);
        await using IAsyncEnumerator<CrashInfo[]> watch = crash.WatchAsync(cancellation.Token).GetAsyncEnumerator(cancellation.Token);
        Assert.IsTrue(await watch.MoveNextAsync());
        Assert.IsEmpty(watch.Current);
        await AddAsync(crash, CrashFile.CoreDump, 7, CoreDumpBuilder.BuildCore(x64: true));
        while (watch.Current.Length == 0) Assert.IsTrue(await watch.MoveNextAsync());
        await AddAsync(crash, CrashFile.RuntimeReport, 7, RuntimeReportTests.ReadSample("exception.json"));
        while (watch.Current.Single().Exception is null) Assert.IsTrue(await watch.MoveNextAsync());
    }

    [TestMethod]
    public async Task WithoutADisk_ACallFails_AndTheServiceGoesOn()
    {
        Directory.Delete(State);
        File.WriteAllText(State, "not a directory");
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\n<0>[    1.0] Kernel panic - not syncing: first", 1);
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using TestMachine machine = await StartAsync(time);
        ICrash crash = machine.Open<ICrash>();
        await AssertFailsAsync(JsonRpcErrorCodes.Unavailable, () => AddAsync(crash, CrashFile.RuntimeReport, 7, "{}"u8.ToArray()));
        CrashInfo info = (await crash.ListAsync()).Single();
        Assert.AreEqual("kernel", info.Component);
        StringAssert.Contains(await ReadAsync(crash, info.Id), "not syncing: first");
        await AssertFailsAsync(JsonRpcErrorCodes.Unavailable, () => crash.BootConfirmedAsync());
        Assert.HasCount(1, Directory.GetFiles(Pstore), "It is the only durable copy.");

        File.Delete(State);
        while (!Directory.Exists(State) || Directory.GetFiles(State, "*.txt").Length == 0)
        {
            time.Advance(CrashService.RetryTime);
            await Task.Delay(20);
        }

        await crash.BootConfirmedAsync();
        Assert.IsEmpty(Directory.GetFiles(Pstore));
        Assert.AreEqual("000001-kernel-0", (await crash.ListAsync()).Single().Id);
    }

    [TestMethod]
    public async Task CrashesOfTheKernel_StayInItsStorage_UntilTheBootIsConfirmed()
    {
        WriteRecord("dmesg-efi_pstore-1", "Panic#1 Part1\n<0>[    1.0] Kernel panic - not syncing: first", 1);
        WriteRecord("dmesg-efi_pstore-2", "Oops#1 Part1\n<4>[    1.0] end of an oops", 2);
        WriteRecord("dmesg-efi_pstore-3", "Oops#1 Part2\n<4>[    0.5] start of an oops", 2);
        WriteRecord("dmesg-efi_pstore-4.enc.z", "nobody can read it", 3);
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        CrashInfo[] crashes = await crash.ListAsync();
        CollectionAssert.AreEqual(new[] { "oops", "panic" }, crashes.Select(static info => info.Signal).ToArray());
        Assert.IsTrue(crashes.All(static info => info is { Component: "kernel", ProcessId: 0, Exception: null, Method: null } && info.Boot == Guid.Empty));
        StringAssert.Contains(await ReadAsync(crash, crashes[0].Id), "start of an oops\n<4>[    1.0] end of an oops\n");
        StringAssert.Contains(await ReadAsync(crash, crashes[1].Id), "cause       Kernel panic - not syncing: first\n");
        Assert.HasCount(4, Directory.GetFiles(Pstore));

        // The service crashes, and the next boot fails too: each crash still has one report.
        await machine.RestartAsync();
        CollectionAssert.AreEqual(crashes, await crash.ListAsync());
        Assert.HasCount(4, Directory.GetFiles(Pstore));

        // The kernel has a problem during this boot. PID 1 has not counted it yet.
        WriteRecord("dmesg-efi_pstore-5", "Oops#1 Part1\nlater", 4);
        await crash.BootConfirmedAsync();
        Assert.AreEqual("dmesg-efi_pstore-5", Path.GetFileName(Directory.GetFiles(Pstore).Single()));
        CollectionAssert.AreEqual(crashes, await crash.ListAsync());
        await crash.BootConfirmedAsync();
    }

    [TestMethod]
    public async Task Confirmation_RetriesOnlyTheRecordsWhoseEraseFailed()
    {
        const string First = "dmesg-efi_pstore-1", Second = "dmesg-efi_pstore-2", Current = "dmesg-efi_pstore-3";
        WriteRecord(First, "Panic#1 Part1\nfirst", 1);
        WriteRecord(Second, "Panic#1 Part1\nsecond", 2);
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        Assert.HasCount(2, await crash.ListAsync());

        // A directory in place of a file makes its deletion fail on Windows and Linux.
        string blocked = Path.Combine(Pstore, First);
        File.Delete(blocked);
        Directory.CreateDirectory(blocked);
        await AssertFailsAsync(JsonRpcErrorCodes.Unavailable, () => crash.BootConfirmedAsync());
        Assert.IsFalse(File.Exists(Path.Combine(Pstore, Second)), "The other record was erased.");

        Directory.Delete(blocked);
        WriteRecord(First, "Panic#1 Part1\nfirst", 1);
        WriteRecord(Current, "Oops#1 Part1\ncurrent boot", 3);
        await crash.BootConfirmedAsync();
        CollectionAssert.AreEqual(new[] { Current }, Directory.GetFiles(Pstore).Select(Path.GetFileName).ToArray());
        Assert.HasCount(2, await crash.ListAsync());
    }

    [TestMethod]
    public async Task OnlyTheLatestCrashesOfTheKernel_GetAReport()
    {
        for (int i = 1; i <= 8; i++) WriteRecord($"dmesg-efi_pstore-{i}", $"Panic#1 Part1\n<0>[    1.0] Kernel panic - not syncing: {i}", i);
        await using TestMachine machine = await StartAsync();
        ICrash crash = machine.Open<ICrash>();
        CrashInfo[] crashes = await crash.ListAsync();
        Assert.HasCount(5, crashes);
        for (int i = 0; i < 5; i++) StringAssert.Contains(await ReadAsync(crash, crashes[i].Id), $"not syncing: {8 - i}\n");
        await crash.BootConfirmedAsync();
        Assert.IsEmpty(Directory.GetFiles(Pstore));
    }

    private Task<TestMachine> StartAsync(TimeProvider? time = null) =>
        TestMachine.StartAsync(new TestMachineOptions { StateDirectory = State, Time = time }, context => new CrashService(context) { Machine = CreateMachine() });

    private CrashMachine CreateMachine()
    {
        var machine = new CrashMachine(s_boot, "gen-1") { PstoreDirectory = Pstore };
        if (LinuxRuntimeInfo.IsSupportedLinuxTarget) return machine;

        // No kernel copies the descriptor, so its number stays the same on its way to the service.
        return machine with
        {
            OpenFile = file =>
            {
                string path = _files[file.DangerousGetRawFd()];
                return (File.OpenRead(path), File.GetLastWriteTimeUtc(path));
            },
        };
    }

    private async Task AddAsync(ICrash crash, CrashFile kind, int processId, byte[] content, string component = "sample.demo", DateTimeOffset? time = null)
    {
        int number = 5000 + _files.Count;
        string path = _files[number] = Path.Combine(_root, $"file-{number}");
        await File.WriteAllBytesAsync(path, content);
        if (time is { } value) File.SetLastWriteTimeUtc(path, value.UtcDateTime);
        using OwnedFd file = LinuxRuntimeInfo.IsSupportedLinuxTarget
            ? LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, System.Text.Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec)).ThrowIfError("open a crash file")
            : OwnedFd.CreateForTesting(number, static _ => 0);
        await crash.AddFileAsync(kind, component, processId, file);
    }

    private static async Task<string> ReadAsync(ICrash crash, string id)
    {
        using var cancellation = new CancellationTokenSource(s_timeout);
        var text = new System.Text.StringBuilder();
        await foreach (string part in crash.ReadReportAsync(id, cancellation.Token))
        {
            Assert.IsLessThanOrEqualTo(16 * 1024, JsonTextLimit.GetBytes(part));
            text.Append(part);
        }

        return text.ToString();
    }

    private static async Task AssertFailsAsync(int code, Func<Task> call) => Assert.AreEqual(code, (await Assert.ThrowsAsync<JsonRpcException>(call)).Code);

    private void WriteRecord(string name, string text, int minute)
    {
        string path = Path.Combine(Pstore, name);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 12, 22, 10, minute, 0, DateTimeKind.Utc));
    }
}
