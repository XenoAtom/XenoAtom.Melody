// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// What the tests rely on, besides the console.
/// </summary>
[TestClass]
public sealed class MelodyVmTests : VmTest
{
    [TestMethod]
    public async Task Starts_again_when_a_port_is_taken()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("QEMU has ports only on Windows, and sockets with a path elsewhere.");
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var attempts = 0;

        await using var vm = await MelodyVm.StartAsync(new()
        {
            FindPorts = count =>
            {
                var ports = MelodyVm.FindFreePorts(count);
                if (++attempts <= count) ports[attempts - 1] = ((IPEndPoint)other.LocalEndpoint).Port;
                return ports;
            },
        });

        Assert.AreEqual(4, attempts, "Each of the three ports was taken once.");
        await vm.Console.WaitForAsync("Melody OS Stage 1 PID 1 starting");
    }

    [TestMethod]
    public async Task Refuses_a_second_machine_of_one_test()
    {
        await using var vm = await MelodyVm.StartAsync(new());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => MelodyVm.StartAsync(new()));
    }

    [TestMethod]
    public void A_copied_disk_has_its_own_content()
    {
        using var disk = VmDisk.CreateBlank(sizeMiB: 1);
        File.WriteAllText(disk.Path, "first");
        using var copy = disk.Copy();
        File.WriteAllText(disk.Path, "second");

        Assert.AreEqual("first", File.ReadAllText(copy.Path));
        disk.Dispose();
        Assert.IsFalse(File.Exists(disk.Path));
        Assert.IsTrue(File.Exists(copy.Path));
    }
}
