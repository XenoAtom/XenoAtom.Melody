// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.RegularExpressions;
using DiscUtils.Fat;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The two copies of the system on a disk: a copy that does not work is abandoned, and the other one runs again.
/// </summary>
[TestClass]
public sealed class CopyTests : VmTest
{
    [TestMethod]
    public async Task Rollback_tries_the_other_copy()
    {
        using var disk = await VmDisk.FromImageAsync();
        await disk.EditEspAsync(static esp =>
        {
            // Copy B gets the kernel of copy A, but its partition stays empty.
            var arguments = ReadArguments(esp, 'A');
            esp.CreateDirectory(GetPath('B', ""));
            foreach (var file in (ReadOnlySpan<string>)[SystemDiskLayout.KernelFileName, SystemDiskLayout.InitramfsFileName]) esp.CopyFile(GetPath('A', file), GetPath('B', file));
            WriteArguments(esp, 'B', arguments);
            WriteArguments(esp, 'A', arguments + " melody.recovery=console");
        });

        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, IsLongTest = true });
        await vm.Console.WaitForAsync(VmConsole.Prompt);

        // From here on, the disk has a place for the log.
        await vm.Console.LeaveAsync("retry");
        await vm.Console.WaitForAsync("Confirmed active generation");
        await vm.ResetAsync();
        await vm.Console.WaitForAsync(VmConsole.Prompt);
        await vm.Console.LeaveAsync("rollback");
        await vm.Console.WaitForAsync("Copy B of the system starts next.");
        await vm.Console.WaitForAsync("Copy B of the system failed its trial: The system root is not available");
        await vm.Console.WaitForAsync("Copy B of the system, with generation 'unknown', did not pass its trial");
        await vm.Console.WaitForAsync(VmConsole.Prompt);
        Assert.Contains("Copy of the system:   A (Default)", await vm.Console.RunAsync("status"));

        // Copy B could not even mount its image, but its log is on the disk.
        await vm.Console.LeaveAsync("retry");
        await vm.Console.WaitForAsync("Confirmed active generation");
        Assert.Contains("Copy B of the system failed its trial: The system root is not available", await vm.LogsAsync(-1));
    }

    [TestMethod]
    public async Task Rollback_after_a_confirmed_trial_starts_the_previous_copy()
    {
        using var disk = await VmDisk.FromImageAsync();
        using var source = await VmDisk.FromImageAsync(await VmImage.BuildAsync("update"));
        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, SecondDisk = source });
        await vm.Console.WaitForAsync("Confirmed active generation");
        var result = await vm.UpdateAsync("melody.test_crash=system-ready-always melody.max_attempts=1");
        Assert.IsTrue(result.Succeeded, result.Message);

        await vm.Console.WaitForAsync("Copy B of the system is the default one from now on.");
        await vm.Console.WaitForAsync(VmConsole.Prompt);
        await vm.Console.LeaveAsync("rollback");

        // The reason of this boot is still Trial, but B has become the default since then.
        var next = await vm.Console.WaitForAsync(new Regex(@"\[melody_boot\] Starting copy ([AB])"));
        Assert.AreEqual("A", next.Groups[1].Value, "Rollback must order A, not reboot into the confirmed B.");
        await vm.Console.WaitForAsync("Copy A of the system is on trial.");
        await vm.Console.WaitForAsync("Copy A of the system is the default one from now on.");
    }

    [TestMethod]
    public async Task An_update_becomes_the_default()
    {
        using var disk = await VmDisk.FromImageAsync();
        var update = await VmImage.BuildAsync("update");
        using var source = await VmDisk.FromImageAsync(update);

        // What a power cut in the middle of an earlier update can leave.
        await disk.EditEspAsync(static esp =>
        {
            foreach (var name in (string[])[SystemDiskLayout.ImageInfoFileName, SystemDiskLayout.KernelFileName, SystemDiskLayout.InitramfsFileName])
                WriteFile(esp, GetPath('B', name), new byte[1 << 20]);
        }, loseAllocations: true);

        await using (var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, SecondDisk = source, IsLongTest = true }))
        {
            await vm.Console.WaitForAsync("Copy A of the system runs.");
            await vm.Console.WaitForAsync("Confirmed active generation");
            var result = await vm.UpdateAsync("melody.grace_sec=50");
            Assert.IsTrue(result.Succeeded, result.Message);

            await vm.Console.WaitForAsync("Copy B of the system is on trial.");
            // In any order.
            await vm.Console.WaitForAsync(new Regex(@"(?=.*Copy B of the system is the default one from now on\.).*DemoApp verification completed: PASS \(", RegexOptions.Singleline));
            Assert.AreEqual(update.GenerationId, (await vm.InspectAsync()).Generation);
            Assert.Contains("melody.grace_sec=50 melody.esp=", await vm.LogsAsync());
            Assert.Contains("Update of copy B, step 6 of 6", await vm.LogsAsync(-1));

            await vm.ResetAsync();
            await vm.Console.WaitForAsync("Copy B of the system runs.");
            await vm.Console.WaitForAsync("Confirmed active generation");
            Assert.Contains("Update of copy B, step 6 of 6", await vm.LogsAsync(-2));
        }

        // The default belongs to the disk, and not to the firmware.
        disk.ForgetFirmware();
        await using var again = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, IsLongTest = true });
        await again.Console.WaitForAsync("Copy B of the system runs.");
        await again.Console.WaitForAsync("Confirmed active generation");
    }

    [TestMethod]
    public async Task Refuses_an_update_beside_a_copy_of_its_disk()
    {
        using var disk = await VmDisk.FromImageAsync();
        using var backup = disk.Copy();
        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, SecondDisk = backup });
        await vm.Console.WaitForAsync("Several disks have the identity");
        await vm.Console.WaitForAsync("Confirmed active generation");

        var result = await vm.UpdateAsync();
        Assert.IsFalse(result.Succeeded, result.Message);
        Assert.Contains("The disks /dev/vda, /dev/vdb have the same identity", result.Message);
    }

    [TestMethod]
    [DataRow("rdinit=/missing", "Kernel panic - not syncing")]
    [DataRow("melody.test_crash=system-start", "exited before readiness")]
    [DataRow("melody.test_crash=hang melody.watchdog_sec=5", "Stopping PID 1 as melody.test_crash=hang asks.")]
    public async Task A_broken_copy_is_abandoned(string arguments, string failure)
    {
        using var disk = await VmDisk.FromImageAsync();
        using var source = await VmDisk.FromImageAsync(await VmImage.BuildAsync("update"));
        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, SecondDisk = source, ExpectPanic = true });
        await vm.Console.WaitForAsync("Confirmed active generation");
        var result = await vm.UpdateAsync(arguments);
        Assert.IsTrue(result.Succeeded, result.Message);

        await vm.Console.WaitForAsync("Starting copy B");
        await vm.Console.WaitForAsync(failure);
        await AssertCopyAIsBackAsync(vm, "Copy A of the system runs.");
    }

    [TestMethod]
    public async Task A_copy_with_a_damaged_kernel_is_abandoned()
    {
        using var disk = await VmDisk.FromImageAsync();
        using var source = await VmDisk.FromImageAsync(await VmImage.BuildAsync("update"));
        await source.EditEspAsync(static esp =>
        {
            // Half a kernel, with a description that fits.
            byte[] kernel;
            using (var file = esp.OpenFile(GetPath('A', SystemDiskLayout.KernelFileName), FileMode.Open, FileAccess.ReadWrite))
            {
                kernel = new byte[file.Length / 2];
                file.ReadExactly(kernel);
                file.SetLength(kernel.Length);
            }

            var path = GetPath('A', SystemDiskLayout.ImageInfoFileName);
            var image = SystemImageInfo.Parse(ReadFile(esp, path));
            WriteFile(esp, path, (image with { Kernel = SystemImageFile.FromBytes(kernel) }).ToJson());
        });

        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, SecondDisk = source, ExpectPanic = true });
        await vm.Console.WaitForAsync("Confirmed active generation");
        var result = await vm.UpdateAsync();
        Assert.IsTrue(result.Succeeded, result.Message);
        await vm.Console.WaitForAsync("Starting copy B");
        await AssertCopyAIsBackAsync(vm, "Copy B of the system was ordered, but it cannot be started");
    }

    [TestMethod]
    public async Task A_power_cut_during_an_update_starts_a_copy_that_works()
    {
        const int stepCount = 6;
        using var disk = await VmDisk.FromImageAsync();
        using var source = await VmDisk.FromImageAsync(await VmImage.BuildAsync("update"));
        for (var step = 1; step <= stepCount; step++)
        {
            Task update;
            await using (var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, SecondDisk = source, KernelArguments = [$"melody.test_crash=update-{step}"], IsLongTest = true }))
            {
                // Also after the power cut of the step before.
                await vm.Console.WaitForAsync("Copy A of the system runs.");
                await vm.Console.WaitForAsync("Confirmed active generation");
                update = vm.UpdateAsync();
                await vm.Console.WaitForAsync($"Stopping the update after step {step}");
            }

            await Assert.ThrowsAsync<Exception>(() => update);
        }

        // The last step was the order for copy B, which is complete.
        await using var last = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, IsLongTest = true });
        await last.Console.WaitForAsync("Copy B of the system is on trial.");
        await last.Console.WaitForAsync("Copy B of the system is the default one from now on.");
    }

    [TestMethod]
    public async Task A_kernel_panic_leaves_its_log()
    {
        using var disk = await VmDisk.FromImageAsync();
        await using (var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, KernelArguments = ["melody.test_crash=kernel"], ExpectPanic = true }))
        {
            // The kernel says this after it has stored its log. The crash can cut what System wrote before it.
            await vm.Console.WaitForAsync("Rebooting in 10 seconds");
        }

        await using var again = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, ExpectPanic = true });
        ICrash crashes = again.Open<ICrash>();
        CrashInfo crash = (await WaitForCrashesAsync(crashes, static all => all.Length == 1)).Single();
        Assert.AreEqual(("kernel", "panic"), (crash.Component, crash.Signal));
        string text = await ReadReportAsync(crashes, crash);
        Assert.Contains("Kernel panic - not syncing: sysrq triggered crash", text);
        Assert.Contains("Crashing the kernel as melody.test_crash=kernel asks.", text);
    }

    private static async Task AssertCopyAIsBackAsync(MelodyVm vm, string firstMessage)
    {
        await vm.Console.WaitForAsync(firstMessage);
        await vm.Console.WaitForAsync("Confirmed active generation");
        Assert.Contains("did not pass its trial", await vm.LogsAsync());
    }

    private static string GetPath(char copy, string file) => $"{SystemDiskLayout.GetCopyFolder(copy)}/{file}".TrimEnd('/').Replace('/', '\\');

    private static string ReadArguments(FatFileSystem esp, char copy) =>
        SystemDiskLayout.ReadCommandLine(ReadFile(esp, GetPath(copy, SystemDiskLayout.BootConfigFileName)));

    private static void WriteArguments(FatFileSystem esp, char copy, string arguments) =>
        WriteFile(esp, GetPath(copy, SystemDiskLayout.BootConfigFileName), SystemDiskLayout.CreateBootConfig(copy, arguments));

    private static byte[] ReadFile(FatFileSystem esp, string path)
    {
        using var file = esp.OpenFile(path, FileMode.Open, FileAccess.Read);
        var content = new byte[file.Length];
        file.ReadExactly(content);
        return content;
    }

    private static void WriteFile(FatFileSystem esp, string path, byte[] content)
    {
        if (esp.FileExists(path)) esp.DeleteFile(path);
        using var file = esp.OpenFile(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(content);
    }
}
