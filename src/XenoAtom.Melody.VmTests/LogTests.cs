// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The log has every message once, also when the log service, System or the whole machine ends.
/// </summary>
[TestClass]
public sealed class LogTests : VmTest
{
    // The first message of PID 1, long before the disk is there.
    private const string FirstMessage = "[melody.init] [bootstrap] #1 ";

    private const string Failure = "melody.log has failed: The process was ended by the signal 9 (SIGKILL).";

    [TestMethod]
    public async Task Stores_what_PID_1_said_before_the_disk()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk });
        await vm.Console.WaitForAsync("Confirmed active generation");

        var log = await vm.LogsAsync();

        AssertOnce(FirstMessage, log);
        AssertOnce("log buffer data + meta data: 2097152 + ", log);
        AssertOnce("Confirmed active generation", log);
    }

    [TestMethod]
    public async Task Keeps_the_last_words_of_System()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.test_crash=system-ready"] });
        await vm.Console.WaitForAsync("exited unexpectedly");
        await vm.Console.WaitForAsync("Confirmed active generation");

        var log = await vm.LogsAsync();

        AssertOnce(FirstMessage, log);
        AssertOnce("Crashing Stage 2 as melody.test_crash=system-ready asks", log);
        AssertOnce("exited unexpectedly", log);
        Assert.DoesNotContain("so it is killed", log);
    }

    [TestMethod]
    public async Task Keeps_the_log_of_a_boot_without_System()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.test_crash=system-start"] }))
        {
            await vm.Console.WaitForAsync(VmConsole.Prompt);
        } // Ends QEMU at once, like a power cut

        await using var again = await StartAgainAsync(disk);

        var log = await again.LogsAsync(-1);
        AssertOnce(FirstMessage, log);
        Assert.Contains("Crashing Stage 2 as melody.test_crash=system-start asks", log);
        AssertOnce("Opening the console of PID 1", log);
        Assert.Contains("did not end normally", log);
        AssertOnce(FirstMessage, await again.LogsAsync());
    }

    [TestMethod]
    public async Task Does_not_end_a_boot_whose_System_is_not_ready_in_time()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using (var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.test_crash=system-hang", "melody.grace_sec=1"] }))
        {
            await vm.Console.WaitForAsync("melody.log is ready");
            await vm.Console.WaitForAsync(VmConsole.Prompt);
        }

        await using var again = await StartAgainAsync(disk);

        var log = await again.LogsAsync(-1);
        Assert.Contains("did not end normally", log);
        Assert.Contains("PID 1 ends this process: stop.", log);
        AssertOnce("Opening the console of PID 1", log);
    }

    [TestMethod]
    public async Task Starts_the_log_service_again()
    {
        using var disk = await VmDisk.CreatePreparedAsync();
        await using var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.test_crash=services"] });
        await vm.Console.WaitForAsync(Failure);
        await vm.Console.WaitForAsync("melody.log is ready");

        var log = await vm.LogsAsync();

        // System wrote the second message while the service did not run.
        AssertOnce("Killing the log, crash and devices services as melody.test_crash=services asks", log);
        AssertOnce(Failure, log);
        AssertOnce(FirstMessage, log);
    }

    // PID 1 does not start a generation again that failed three times, unless this boot allows more attempts.
    private static async Task<MelodyVm> StartAgainAsync(VmDisk disk)
    {
        var vm = await MelodyVm.StartAsync(new() { Disk = disk, KernelArguments = ["melody.max_attempts=4"] });
        await vm.Console.WaitForAsync("Confirmed active generation");
        return vm;
    }

    private static void AssertOnce(string text, string log)
        => Assert.AreEqual(1, log.Split(text).Length - 1, $"The log must have '{text}' once:\n{log}");
}
