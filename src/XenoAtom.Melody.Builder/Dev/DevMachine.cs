// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Builder.Dev;

/// <summary>The VM of <c>dev</c> as the command <c>melody</c> knows it: with a name, paired with this PC, and reachable on a port of it.</summary>
internal sealed class DevMachine
{
    /// <summary>The name of a VM when nobody chooses another one.</summary>
    internal const string DefaultName = "melody-vm";

    private readonly DeviceStore _store;
    private readonly KnownDevice _device;
    private readonly string _pairingPath;

    private DevMachine(DeviceStore store, KnownDevice device, string pairingPath)
    {
        _store = store;
        _device = device;
        _pairingPath = pairingPath;
    }

    /// <summary>Gets the name of the machine.</summary>
    internal string Name => _device.Name;

    /// <summary>Pairs a VM with this PC. A VM keeps its key as long as it keeps its name.</summary>
    /// <param name="name">Its name, or <see langword="null"/> for the first of <c>melody-vm</c>, <c>melody-vm-2</c> and so on that no other machine uses.</param>
    /// <param name="folder">The folder of the VM.</param>
    /// <param name="store">The machines that this PC knows.</param>
    /// <param name="key">The key of this PC.</param>
    /// <returns>The machine. This PC knows it after <see cref="Save"/>.</returns>
    /// <exception cref="ArgumentException">The name is not possible, or another machine uses it.</exception>
    internal static DevMachine Pair(string? name, string folder, DeviceStore store, PcKey key)
    {
        folder = Path.GetFullPath(folder);
        if (name is null)
        {
            name = DefaultName;
            for (int number = 2; IsUsed(name); number++) name = $"{DefaultName}-{number}";
        }
        else if (IsUsed(name))
        {
            throw new ArgumentException($"Another machine has the name '{name}'. Choose another one with --name, or leave this option out.");
        }

        string path = Path.Combine(folder, PairingFile.FileName);
        PairingFile pairing = VmPairing.Prepare(path, name, key);
        return new DevMachine(store, new KnownDevice { Name = name, Address = "127.0.0.1", Port = FindFreePort(), MachineKey = pairing.GetMachineKeyHash() }, path);

        // One that has ended gives its name away, except a real machine, of which nobody knows it here.
        bool IsUsed(string name) => store.Find(name) is { IsPossible: true } device && !(device.Vm is { } vm && Path.GetFullPath(vm.Folder).Equals(folder, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Adds to the VM what it needs, so that this PC reaches it.</summary>
    /// <param name="options">The options of QEMU.</param>
    internal void Configure(QemuProfileOptions options)
    {
        options.PairingFilePath = _pairingPath;
        options.ForwardedPorts = [.. options.ForwardedPorts, new ForwardedPort(_device.Port, KnownDevice.DefaultPort)];
    }

    /// <summary>Tells the tools of this PC about the VM. It stays known after its end, so that <c>melody vm start</c> can start it again.</summary>
    /// <param name="vm">The VM.</param>
    internal void Save(VirtualMachine vm) => _store.Save(_device with { Vm = vm });

    /// <summary>Describes a VM for the tools of this PC.</summary>
    /// <param name="plan">How QEMU was started.</param>
    /// <param name="processId">Its process.</param>
    /// <returns>The VM, or <see langword="null"/> when it has ended already. QEMU tells why.</returns>
    internal static VirtualMachine? Describe(QemuLaunchPlan plan, int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return VirtualMachine.Create(process, plan.VmStateDirectory) with { Qmp = plan.QmpEndpoint, Console = plan.SerialLogPath, Program = plan.ExecutablePath, Arguments = [.. plan.Arguments] };
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    // Another program can take it before QEMU does. QEMU then ends and says so.
    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
