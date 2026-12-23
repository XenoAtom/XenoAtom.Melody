// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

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
        var portCount = 0;

        await using var vm = await MelodyVm.StartAsync(new()
        {
            FindPorts = count =>
            {
                portCount = count;
                var ports = MelodyVm.FindFreePorts(count);
                if (++attempts <= count) ports[^attempts] = ((IPEndPoint)other.LocalEndpoint).Port;
                return ports;
            },
        });

        Assert.AreEqual(portCount + 1, attempts, "Each port was taken once.");
        await vm.Console.WaitForAsync("Melody OS Stage 1 PID 1 starting");
    }

    [TestMethod]
    public async Task Forwards_ports_and_pulls_the_cable()
    {
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var attempts = 0;

        await using var vm = await MelodyVm.StartAsync(new()
        {
            ForwardedPorts = [7700, 7701],
            FindPorts = count =>
            {
                var ports = MelodyVm.FindFreePorts(count);
                if (++attempts == 1) ports[^1] = ((IPEndPoint)other.LocalEndpoint).Port;
                return ports;
            },
        });

        Assert.AreEqual(2, attempts, "The last port was taken once.");
        Assert.AreNotEqual(vm.GetPort(7700), vm.GetPort(7701));
        foreach (var port in (ReadOnlySpan<int>)[7700, 7701])
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, vm.GetPort(port));
        }

        Assert.ThrowsExactly<ArgumentException>(() => vm.GetPort(80));
        await vm.SetCableAsync(false);
        await vm.SetCableAsync(true);
    }

    [TestMethod]
    public async Task Refuses_a_second_machine_of_one_test()
    {
        await using var vm = await MelodyVm.StartAsync(new());
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => MelodyVm.StartAsync(new()));
    }

    [TestMethod]
    public async Task Does_not_talk_to_another_program_after_the_end_of_QEMU()
    {
        await using var vm = await MelodyVm.StartAsync(new());
        using (var qemu = Process.GetProcessById(vm.ProcessId!.Value))
        {
            qemu.Kill();
            await qemu.WaitForExitAsync();
        }

        // The operating system gives the port back a moment later. When somebody else gets it first, the result must be the same.
        using var other = new TcpListener(IPAddress.Loopback, vm.GetPort(KnownDevice.DefaultPort));
        for (var attempt = 0; attempt < 50 && !other.Server.IsBound; attempt++)
        {
            try
            {
                other.Start();
            }
            catch (SocketException)
            {
                await Task.Delay(100);
            }
        }

        var failure = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => vm.Open<IServices>().ListAsync());
        Assert.Contains("QEMU has ended", failure.Message);
        Assert.Contains("serial.log ---", failure.Message); // Its folder is another one when the path of a socket would be too long.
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
