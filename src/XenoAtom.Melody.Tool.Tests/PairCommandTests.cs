// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>Two PCs with one machine. Each one is a folder of a user.</summary>
[TestClass]
[DoNotParallelize] // The folder of the user is an environment variable.
public sealed class PairCommandTests
{
    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task ASecondPc_TypesWhatTheFirstOneShows()
    {
        PairedMachine.RequireTls13();
        await using ToolHome home = await ToolHome.StartAsync();
        string first = home.Machine.Folder, second = Path.Combine(first, "laptop");

        // On the second PC.
        Use(second);
        (int exitCode, string output, _) = await ToolHome.RunAsync(["pair", "show", "--json"]);
        Assert.AreEqual(0, exitCode);
        string key = JsonElement.Parse(output).GetProperty("key").GetString()!;
        Assert.AreEqual(PcKey.LoadOrCreate(second).Hash, key);
        (_, output, _) = await ToolHome.RunAsync(["pair", "show"]);
        Assert.Contains($"melody pair add {key} --name ", output);

        // On the first one.
        Use(first);
        (exitCode, output, _) = await ToolHome.RunAsync(["pair", "add", key, "--name", "laptop", "--device", "test-vm"]);
        Assert.AreEqual(0, exitCode);
        Assert.Contains("test-vm lets laptop in now.", output);
        string[] command = output.Split('\n')[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.AreSequenceEqual(["melody", "pair", "join", home.Machine.Known.MachineKey, "--name", "test-vm", "--address", $"127.0.0.1:{home.Machine.Known.Port}"], command);

        // On the second one again.
        Use(second);
        (exitCode, output, _) = await ToolHome.RunAsync(command[1..]);
        Assert.AreEqual(0, exitCode);
        Assert.Contains("Online", output);
        Assert.AreEqual(home.Machine.Known, new DeviceStore().Find("test-vm"));
        (_, output, _) = await ToolHome.RunAsync(["pair", "list"]);
        string[] lines = output.Split('\n');
        Assert.HasCount(3, lines);
        Assert.Contains("has paired the machine", lines[1]);
        Assert.DoesNotContain("this PC", lines[1]);
        Assert.StartsWith("laptop", lines[2]);
        Assert.EndsWith("this PC", lines[2]);
        (exitCode, _, string error) = await ToolHome.RunAsync(["pair", "remove", "laptop"]);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("'laptop' is this PC", error);

        Use(first);
        (exitCode, _, error) = await ToolHome.RunAsync(["pair", "remove", "laptop"]);
        Assert.AreEqual(0, exitCode, error);
        Use(second);
        (exitCode, output, _) = await ToolHome.RunAsync(["devices"]);
        Assert.Contains("does not let this PC in", output);
    }

    [TestMethod]
    public void AMachineThatIsJoined_HasAnAddress()
    {
        string folder = Directory.CreateTempSubdirectory("melody-join-").FullName, key = new('a', 64), otherKey = new('b', 64);
        try
        {
            var store = new DeviceStore(folder);
            Check(null, "melody-aaaaaaaa.local", 7700);
            Check("192.168.1.50", "192.168.1.50", 7700);
            Check("192.168.1.50:7000", "192.168.1.50", 7000);
            Check("[fe80::1]:7000", "fe80::1", 7000);
            Check("fe80::1", "fe80::1", 7700);
            Check("lab-pc.example:7000", "lab-pc.example", 7000);
            foreach (string address in (string[])["", "http://lab-pc", "lab-pc:0", "lab-pc:70000", "lab-pc:x", "a b", "lab-pc:1:2"]) Assert.ThrowsExactly<ArgumentException>(() => store.Join("lab-pc", key, address, replaces: false), address);
            Assert.ThrowsExactly<ArgumentException>(() => store.Join("Lab", key, null, replaces: false));
            Assert.ThrowsExactly<ArgumentException>(() => store.Join("lab-pc", "abc", null, replaces: false));

            Assert.Contains("knows another machine 'lab-pc'", Assert.ThrowsExactly<MelodyDeviceException>(() => store.Join("lab-pc", otherKey, null, replaces: false)).Message);
            Assert.AreEqual(key, store.Find("lab-pc")!.MachineKey);
            store.Join("lab-pc", otherKey, null, replaces: true);
            Assert.AreEqual(otherKey, store.Find("lab-pc")!.MachineKey);

            void Check(string? address, string host, int port)
            {
                store.Join("lab-pc", key, address, replaces: false);
                KnownDevice device = store.Find("lab-pc")!;
                Assert.AreEqual((host, port, key), (device.Address, device.Port, device.MachineKey));
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    [DataRow("DESK", "desk")]
    [DataRow("Alex's PC", "alexspc")]
    [DataRow("2-DESKTOP-1A", "desktop-1a")]
    [DataRow("\u30d1\u30bd\u30b3\u30f3", "pc")]
    public void TheNameOfAPc_IsOneThatAMachineAccepts(string machineName, string name) => Assert.AreEqual(name, PairCommand.GetName(machineName));

    private static void Use(string folder) => Environment.SetEnvironmentVariable(MelodyHome.Variable, folder);
}
