// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using XenoAtom.Logging;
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
        File.WriteAllText(Path.Combine(Modules, "modules.dep"), "kernel/disk.ko:\nkernel/mouse.ko:\nkernel/hanging.ko:\nkernel/unsigned.ko:\nkernel/r8169.ko:\nkernel/simpledrm.ko:\n");
        File.WriteAllText(Path.Combine(Modules, "modules.alias"), "alias test:disk* disk\nalias test:mouse* mouse\nalias test:hanging* hanging\nalias test:unsigned* unsigned\nalias pci:v000010ECd00008125sv* r8169\n");
        File.WriteAllText(PciNamesFile, """
            # A comment
            8086  Intel Corporation
            	15f3  Ethernet Controller I225-V
            		8086 0000  A variant
            	7a70  Wi-Fi 6 AX201
            10ec  Realtek Semiconductor Co., Ltd.
            	8125  RTL8125 2.5GbE Controller
            C 02  Network controller
            	15f3  Not a card
            """);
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

    /// <summary>Gets the messages of the kernel, or <see langword="null"/> for a machine without a log.</summary>
    internal FakeKernelLog? KernelLog { get; set; } = new();

    internal Task<TestMachine> StartAsync(TimeProvider? time = null) =>
        TestMachine.StartAsync(new TestMachineOptions { Time = time, Output = Log.Enqueue }, context => new DevicesService(context, KernelLog) { Machine = CreateMachine() });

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

    /// <summary>Gives a device to a driver.</summary>
    internal void SetDriver(string path, string driver) => File.CreateSymbolicLink(Path.Combine(Sys, "devices", path, "driver"), Path.Combine(Sys, "bus", driver));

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

    private string PciNamesFile => Path.Combine(_root, "pci.ids");

    private DeviceMachine CreateMachine() => new()
    {
        SysfsRoot = Sys, DevRoot = Dev, ModulesFolder = Modules, PciNamesFile = PciNamesFile, LoadModule = Load, DriverLimit = DriverLimit,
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

/// <summary>The warnings of the kernel.</summary>
internal sealed class FakeKernelLog : ILog
{
    /// <summary>Gets or sets the messages.</summary>
    internal string[] Messages { get; set; } = [];

    /// <summary>Gets or sets what happens before the first message.</summary>
    internal Func<CancellationToken, Task> BeforeAsync { get; set; } = static _ => Task.CompletedTask;

    /// <summary>Gets how often somebody has asked.</summary>
    internal int Queries;

    public async IAsyncEnumerable<LogEntry> QueryAsync(LogQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Queries);
        Assert.AreEqual(new LogQuery(0, LogLevel.Warn, "kernel", 1000), query);
        await BeforeAsync(cancellationToken);
        foreach (string message in Messages) yield return new LogEntry(1, default, default, LogLevel.Warn, "kernel", 0, "", 0, message, null);
    }

    public IAsyncEnumerable<LogEntry> FollowAsync(LogQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();

    public IAsyncEnumerable<LogBoot> ListBootsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task AddSourceAsync(LogSource source, OwnedFd socket, CancellationToken cancellationToken) => throw new NotSupportedException();
}
