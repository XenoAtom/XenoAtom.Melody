// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using DiscUtils.Fat;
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
            WriteArguments(esp, 'A', arguments + " melody.recovery=1");
        });

        await using var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk });
        await vm.Console.WaitForAsync("melody-recovery> ");
        await vm.Console.LeaveAsync("rollback");
        await vm.Console.WaitForAsync("Copy B of the system starts next.");
        await vm.Console.WaitForAsync("Copy B of the system failed its trial: The system root is unavailable");
        await vm.Console.WaitForAsync("Copy B of the system, with generation 'unknown', did not pass its trial");
        await vm.Console.WaitForAsync("melody-recovery> ");
        Assert.Contains("Copy of the system:   A (Default)", await vm.Console.RunAsync("status"));

        // Copy B could not even mount its image, but its log is on the disk.
        await vm.Console.LeaveAsync("retry");
        await vm.Console.WaitForAsync("Confirmed active generation");
        Assert.Contains("Copy B of the system failed its trial: The system root is unavailable", await vm.LogsAsync(-1));
    }

    [TestMethod]
    public async Task A_kernel_panic_leaves_its_log()
    {
        using var disk = await VmDisk.FromImageAsync();
        await using (var vm = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, KernelArguments = ["melody.test_crash=kernel"], ExpectPanic = true }))
        {
            await vm.Console.WaitForAsync("Crashing the kernel as melody.test_crash=kernel asks.");
            await vm.Console.WaitForAsync("Rebooting in 10 seconds");
        }

        // It shows the panic of the boot before.
        await using var again = await MelodyVm.StartAsync(new() { Firmware = VmFirmware.Uefi, Disk = disk, KernelArguments = ["melody.recovery=1"], ExpectPanic = true });
        await again.Console.WaitForAsync("melody-recovery> ");
        var crashes = await again.Console.RunAsync("crashes");
        Assert.Contains("Kernel panic - not syncing: sysrq triggered crash", crashes);
        Assert.Contains("Crashing the kernel as melody.test_crash=kernel asks.", crashes);
    }

    private static string GetPath(char copy, string file) => $"{SystemDiskLayout.GetCopyFolder(copy)}/{file}".TrimEnd('/').Replace('/', '\\');

    private static string ReadArguments(FatFileSystem esp, char copy)
    {
        using var reader = new StreamReader(esp.OpenFile(GetPath(copy, SystemDiskLayout.BootConfigFileName), FileMode.Open, FileAccess.Read), Encoding.ASCII);
        const string key = "cmdline=";
        return reader.ReadToEnd().Split('\n').Single(static line => line.StartsWith(key, StringComparison.Ordinal))[key.Length..];
    }

    private static void WriteArguments(FatFileSystem esp, char copy, string arguments)
    {
        var path = GetPath(copy, SystemDiskLayout.BootConfigFileName);
        if (esp.FileExists(path)) esp.DeleteFile(path);
        using var file = esp.OpenFile(path, FileMode.CreateNew, FileAccess.Write);
        file.Write(SystemDiskLayout.CreateBootConfig(copy, arguments));
    }
}
