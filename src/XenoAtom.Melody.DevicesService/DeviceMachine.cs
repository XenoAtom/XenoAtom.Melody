// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.DevicesService;

/// <summary>What the service needs of the machine.</summary>
internal sealed class DeviceMachine
{
    /// <summary>Gets where the kernel shows its devices.</summary>
    internal string SysfsRoot { get; init; } = "/sys";

    /// <summary>Gets the folder with the files of the devices.</summary>
    internal string DevRoot { get; init; } = "/dev";

    /// <summary>Gets the folder with the modules of the running kernel.</summary>
    internal required string ModulesFolder { get; init; }

    /// <summary>Gets the list with the names of all PCI devices.</summary>
    internal string PciNamesFile { get; init; } = "/usr/share/hwdata/pci.ids";

    /// <summary>Gets how a module is loaded. It can take long, or never end.</summary>
    internal required Func<string, LinuxResult> LoadModule { get; init; }

    /// <summary>Gets how long the other devices wait for a driver.</summary>
    internal TimeSpan DriverLimit { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Gets what sets the owners, modes and links.</summary>
    internal DeviceNodePolicyApplier Files { get; init; } = new();

    /// <summary>Gets the events of the kernel, from before the start of the process.</summary>
    internal required UeventMonitor Events { get; init; }

    /// <summary>Gets what waits on the loop until there are events to read.</summary>
    internal required Func<CancellationToken, ValueTask> WaitForEventsAsync { get; init; }

    internal static DeviceMachine Get(ServiceContext context)
    {
        OwnedFd socket = context.TakeDescriptor("uevents") ?? throw new InvalidOperationException("System did not give the socket 'uevents'.");
        LoopWatch watch = context.Loop.Watch(socket);

        // A flood of events should not keep the clients from the state in between.
        var events = new UeventMonitor { DrainTimeLimit = TimeSpan.FromMilliseconds(250) };
        events.Subscribe(socket);
        using OwnedFd? commandLine = context.TakeDescriptor(ModuleOptions.DescriptorName);
        var kernel = new ModuleLoader { Options = commandLine is null ? ModuleOptions.None : ModuleOptions.Read(commandLine) };
        return new DeviceMachine
        {
            ModulesFolder = $"/lib/modules/{LinuxProcess.Uname().ThrowIfError("uname").Release}",
            LoadModule = path => kernel.LoadFile(path, ""),
            Events = events,
            WaitForEventsAsync = async cancellationToken => await watch.WaitAsync(EpollEvents.In, cancellationToken),
        };
    }
}
