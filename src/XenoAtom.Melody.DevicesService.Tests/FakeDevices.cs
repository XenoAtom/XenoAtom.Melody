// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.DevicesService.Tests;

/// <summary>A machine whose <c>/sys</c> and <c>/dev</c> are folders. The test plugs devices in and out.</summary>
internal sealed class FakeDevices : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("melody-devices-").FullName;

    internal FakeDevices()
    {
        Directory.CreateDirectory(Path.Combine(Sys, "devices"));
        Directory.CreateDirectory(Dev);
        Directory.CreateDirectory(Modules);
        File.WriteAllText(Path.Combine(Modules, "modules.dep"), "kernel/disk.ko:\nkernel/mouse.ko:\nkernel/hanging.ko:\nkernel/unsigned.ko:\n");
        File.WriteAllText(Path.Combine(Modules, "modules.alias"), "alias test:disk* disk\nalias test:mouse* mouse\nalias test:hanging* hanging\nalias test:unsigned* unsigned\n");
    }

    internal FakeUeventKernel Kernel { get; private set; } = new();

    /// <summary>Gets the mode and the owner of each file in <c>/dev</c>.</summary>
    internal ConcurrentDictionary<string, string> Files { get; } = [];

    /// <summary>Gets the modules in the order in which they were loaded.</summary>
    internal ConcurrentQueue<string> Loaded { get; } = [];

    /// <summary>Gets what the kernel does for a module. Without it, the module is loaded.</summary>
    internal ConcurrentDictionary<string, Func<LinuxResult>> Drivers { get; } = [];

    internal TimeSpan DriverLimit { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Gets what the services have logged.</summary>
    internal ConcurrentQueue<string> Log { get; } = [];

    internal Task<TestMachine> StartAsync(TimeProvider? time = null) =>
        TestMachine.StartAsync(new TestMachineOptions { Time = time, Output = Log.Enqueue }, context => new DevicesService(context) { Machine = CreateMachine() });

    /// <summary>Adds a device without an event, as one that was there before.</summary>
    /// <param name="path">Its path below <c>/devices</c>.</param>
    internal void Add(string path, string subsystem, string? file = null, string? modalias = null, params ReadOnlySpan<(string Name, string Value)> attributes)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Sys, "devices", path)).FullName;
        foreach ((string name, string value) in attributes)
        {
            string attribute = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(attribute)!);
            File.WriteAllText(attribute, value + "\n");
        }

        File.WriteAllText(Path.Combine(folder, "uevent"), $"SUBSYSTEM={subsystem}\n{(file is null ? "" : $"DEVNAME={file}\nMAJOR=1\nMINOR=1\n")}{(modalias is null ? "" : $"MODALIAS={modalias}\n")}");
    }

    /// <summary>Plugs a device in.</summary>
    internal void Plug(string path, string subsystem, string? file = null, string? modalias = null, params ReadOnlySpan<(string Name, string Value)> attributes)
    {
        Add(path, subsystem, file, modalias, attributes);
        Kernel.Send("add", "/devices/" + path, file, subsystem: subsystem, modalias: modalias);
    }

    /// <summary>Removes a device without an event.</summary>
    internal void Remove(string path) => Directory.Delete(Path.Combine(Sys, "devices", path), recursive: true);

    /// <summary>Begins a new socket, as System does it for each instance.</summary>
    internal void OpenNewSocket() => Kernel = new();

    private string Sys => Path.Combine(_root, "sys");

    private string Dev => Path.Combine(_root, "dev");

    private string Modules => Path.Combine(_root, "modules");

    private DeviceMachine CreateMachine() => new()
    {
        SysfsRoot = Sys, DevRoot = Dev, ModulesFolder = Modules, LoadModule = Load, DriverLimit = DriverLimit,
        Files = new DeviceNodePolicyApplier((path, mode, uid, gid) =>
        {
            // As in the sandbox.
            if (Path.GetFileName(path) == "null") return LinuxError.ReadOnlyFileSystem;
            Files[Path.GetRelativePath(Dev, path).Replace('\\', '/')] = $"{Convert.ToString(mode, 8)} {uid}:{gid}";
            return LinuxResult.Success;
        }),
        Events = new UeventMonitor(Kernel.Receive, Kernel.Time),
        WaitForEventsAsync = Kernel.WaitAsync,
    };

    private LinuxResult Load(string path)
    {
        string name = Path.GetFileNameWithoutExtension(path);
        Loaded.Enqueue(name);
        return Drivers.TryGetValue(name, out Func<LinuxResult>? load) ? load() : LinuxResult.Success;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
