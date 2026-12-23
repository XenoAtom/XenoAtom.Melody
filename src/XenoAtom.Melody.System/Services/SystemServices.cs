// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Process;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The services of the machine: puts together the manager, the broker, the launcher and the logs, and starts the target.</summary>
/// <remarks>Any thread can use it.</remarks>
internal sealed class SystemServices
{
    /// <summary>The virtio-serial port over which a test on the PC calls services.</summary>
    internal const string RpcPortPath = "/dev/virtio-ports/org.xenoatom.melody.rpc";

    /// <summary>The parameter of the kernel that replaces the default target.</summary>
    private const string TargetParameter = "melody.target";

    private const string DevicesReady = "devices.ready";

    // The first pass of the devices service ends after 8 seconds at the latest.
    private static readonly TimeSpan s_devicesLimit = TimeSpan.FromSeconds(10);

    // It stores the last kernel panics and erases them in the firmware. PID 1 gives System 15 seconds to end, and the services need up to 10 of them.
    private static readonly TimeSpan s_confirmLimit = TimeSpan.FromSeconds(3);

    // Each connection of a service is one of them.
    private const int MaxOpenFiles = 65536;

    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly ServiceManager _manager;
    private readonly ConnectionBroker _broker;
    private readonly ServiceLogs _logs;
    private readonly ServiceCrashes _crashes;
    private readonly SystemClient _system;
    private readonly LogReader _logReader;
    private readonly KeptDescriptors _kept = new();
    private readonly SystemReporter _reporter;
    // Only in a development image: the paired PC can change what runs.
    private readonly DeploymentManager? _deployments;
    private readonly SystemLink? _link;
    private readonly ServiceSettings _settings;
    private readonly Action<SystemEnd> _end;
    private readonly GenerationStore _generations;
    private readonly BootTarget _target;
    private RpcPort? _port;
    private volatile string? _nextGeneration;

    /// <summary>Reads the settings of the services too. The plan belongs to the manager from then on.</summary>
    private SystemServices(BootPlan plan, ServicePolicy policy, LaunchSettings settings, GenerationStore generations, BootConfig config, BootTarget target, SystemLink? link, Action<SystemEnd> end)
    {
        _link = link;
        _generations = generations;
        _target = target;
        // Whoever ends System may wait for a lock, and the loop goes on meanwhile.
        _end = reason => Task.Run(() => end(reason));
        ServiceSockets sockets = new LinuxSockets();
        TimeProvider time = TimeProvider.System;
        var launcher = new LinuxServiceLauncher(settings, sockets);
        _manager = new ServiceManager(plan, policy, launcher, time, Random.Shared);
        _broker = new ConnectionBroker(_manager, sockets, time);
        _logs = new ServiceLogs(plan, _manager, _broker, sockets, time);
        _system = new SystemClient(_manager, _broker, sockets, time);
        _logReader = new LogReader(_manager, _system, time);
        _crashes = new ServiceCrashes(plan, _manager, _system, new LinuxCrashFiles(), time);
        _settings = ServiceSettings.Load(() => _manager.Plan, config.Settings, ServiceSettings.FilePath);
        launcher.Attach(_manager, _broker, _logs, _crashes, _kept, _settings);
        if (plan.IsDevelopment)
        {
            // Before the reporter: what it hears about a failure, the deployment has written down for the next System.
            var storage = new DeploymentStorage(DeploymentStorage.ServicesFolder, MelodySharedFrameworkInfo.PersistentSharedFrameworksRoot, MelodySharedFrameworkInfo.DefaultSharedFrameworksRoot, generations);
            var machine = new LinuxDeploymentMachine(_system, (disk, extraArguments, cancellationToken) => SystemUpdate.RunAsync(config, settings.GenerationId, disk, extraArguments, cancellationToken),
                message => End(message, SystemContracts.Provider));
            _deployments = new DeploymentManager(_manager, storage, machine, settings.GenerationId, DeploymentRecord.Folder, time) { Refusal = DescribeRefusal(target) };
        }
        _reporter = new SystemReporter(_manager, Send, settings.GenerationId, config.ConfirmPeriod, _deployments?.CanBeReady ?? Task.CompletedTask, _end, time);
    }

    /// <summary>Tells why nothing can be deployed, or <see langword="null"/> in the normal system.</summary>
    /// <param name="target">What PID 1 asks for.</param>
    internal static string? DescribeRefusal(BootTarget target) => target.IsNormal
        ? null
        : $"Nothing can be deployed in the {target.Name} mode, because the System and the services of the read-only image run there. "
            + (target.Disk is { } disk ? $"The normal system starts when the disk '{disk}' is prepared." : $"The normal system does not run: {target.Reason} Restart the machine to try it again.");

    /// <summary>Sends a message to PID 1. On the loop.</summary>
    private bool Send(SystemMessage message)
    {
        if (_link is not null && !_link.TrySend(message)) return false;
        if (message.Kind == SystemMessageKind.Ready && _target.IsNormal) _crashes.ConfirmBoot();
        return true;
    }

    /// <summary>Starts the target of the generation beside System.</summary>
    /// <param name="config">The parameters of the kernel.</param>
    /// <param name="generationId">The generation.</param>
    /// <param name="target">What PID 1 asks for.</param>
    /// <param name="link">The link to PID 1, or <see langword="null"/> without PID 1.</param>
    /// <param name="end">Ends System, when PID 1, a service or a caller asks for it, or when the target cannot work. It is called from any thread, also more than once.</param>
    /// <returns>The services. They start in the background.</returns>
    /// <exception cref="IOException">A file of the generation cannot be read.</exception>
    /// <exception cref="InvalidDataException">A file of the generation is not valid.</exception>
    internal static async Task<SystemServices> StartAsync(BootConfig config, string generationId, BootTarget target, SystemLink? link, Action<SystemEnd> end)
    {
        string folder = AppContext.BaseDirectory;
        var plan = new BootPlan { DefaultTarget = "none", Targets = new(StringComparer.Ordinal) { ["none"] = new() }, Services = [] };
        var policy = new ServicePolicy { Rules = [] };
        GenerationStore generations = SystemUpdate.OpenGenerations();
        if (FindServices(folder, generations) is { } found)
        {
            folder = found;
            plan = BootPlan.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, BootPlan.FileName)).ConfigureAwait(false));
            policy = ServicePolicy.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, ServicePolicy.FileName)).ConfigureAwait(false));
        }
        else
        {
            Log.Error("Neither this generation nor the image has services, so nothing stores the log.");
        }

        string bootId = (await File.ReadAllTextAsync("/proc/sys/kernel/random/boot_id").ConfigureAwait(false)).Trim();
        PrepareKernel(config);
        if (plan.IsDevelopment) LinuxDeploymentMachine.MountServicesFolder();
        foreach (string parameter in config.IgnoredParameters) Log.Warn($"The kernel parameter '{parameter}' has no effect, because it is not valid.");

        var services = new SystemServices(plan, policy, new LaunchSettings(folder, generationId, bootId, config.Mode == MelodyBootMode.Dev), generations, config, target, link, end);
        await services._manager.Loop.InvokeAsync(() =>
        {
            services.Start(GetTarget(config, plan, target));
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        if (config.DevChannelEnabled) services.OpenPort();
        return services;
    }

    /// <summary>
    /// Finds the generation whose services start: the one of System, or the one of the image, because a machine that compiles System does
    /// not compile services. PID 1 has checked the files of both.
    /// </summary>
    /// <param name="folder">The folder of System.</param>
    /// <param name="generations">The generations of the machine.</param>
    /// <returns>The folder of the generation, or <see langword="null"/> when there are no services.</returns>
    internal static string? FindServices(string folder, GenerationStore generations)
    {
        if (HasServices(folder)) return folder;
        return generations.ImageGenerationId is { } image && generations.GetGenerationDirectory(image) is var imageFolder && HasServices(imageFolder) ? imageFolder : null;

        static bool HasServices(string folder) => File.Exists(Path.Combine(folder, BootPlan.FileName));
    }

    /// <summary>Reads the log as text. See <see cref="LogReader.ReadAsync"/>.</summary>
    internal Task<string> ReadLogAsync(int boot, bool warningsOnly, int count, CancellationToken cancellationToken) => _logReader.ReadAsync(boot, warningsOnly, count, cancellationToken);

    /// <summary>Creates what prepares the disk of the machine.</summary>
    /// <param name="config">The parameters of the kernel.</param>
    internal SetupRunner CreateSetup(BootConfig config) => new(_manager, _system, config, TimeProvider.System);

    /// <summary>Gets whether PID 1 knows that the generation works.</summary>
    internal bool IsConfirmed => _reporter.IsReadySent;

    /// <summary>Gets the generation that starts after <see cref="SystemEnd.Restart"/>, or <see langword="null"/> when nobody has asked for one.</summary>
    internal string? NextGeneration => _nextGeneration;

    /// <summary>Waits until the devices have their drivers and rights, for 10 seconds at most. The display and the input need them.</summary>
    internal async Task WaitForDevicesAsync(CancellationToken cancellationToken)
    {
        for (long start = Environment.TickCount64; !cancellationToken.IsCancellationRequested;)
        {
            (bool isReady, string? obstacle) = default((bool, string?));
            await _manager.Loop.InvokeAsync(() =>
            {
                (isReady, obstacle) = _manager.GetCondition(DevicesReady);
                return Task.CompletedTask;
            }).ConfigureAwait(false);
            if (isReady) return;
            if (Environment.TickCount64 - start >= s_devicesLimit.TotalMilliseconds) obstacle ??= $"They are not ready after {s_devicesLimit.TotalSeconds:0} s.";
            if (obstacle is not null)
            {
                Log.Warn($"The display and the input do not wait for the devices any more, and may not find theirs. {obstacle}");
                return;
            }
            await Task.Delay(20, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>What System does besides the services works. PID 1 confirms the generation a while later, when nothing has failed until then.</summary>
    internal void SetHostReady() => _manager.Loop.Post(static state => ((SystemReporter)state!).SetHostReady(), _reporter);

    /// <summary>Kills the services that System itself needs, to test that nothing is lost until they run again.</summary>
    internal void KillServices() => _manager.Loop.Post(static state =>
    {
        foreach (string service in (ReadOnlySpan<string>)[ServiceStopOrder.LogService, ServiceCrashes.CrashService, "melody.devices"]) ((ServiceManager)state!).GetReadyProcess(service)?.Kill();
    }, _manager);

    /// <summary>Sends a signal to the process of a service, to test what happens when it dies or hangs.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="signal">The number of the signal.</param>
    internal void SendSignal(string service, int signal) => _manager.Loop.Post(_ =>
    {
        int? processId = Array.Find(_manager.List(), status => status.Id == service)?.ProcessId;
        LinuxError error = processId is { } id ? Send(id, signal) : LinuxError.NoSuchProcess;
        if (error != LinuxError.None) Log.Warn($"The signal {signal} does not reach {service}: {error}.");

        static LinuxError Send(int processId, int signal)
        {
            LinuxResult<OwnedFd> opened = PidFd.Open(processId);
            if (opened.IsError) return opened.Error;
            using OwnedFd process = opened.Value;
            using FdLease lease = process.Borrow();
            return PidFd.SendSignal(lease.Fd, signal).Error;
        }
    }, null);

    /// <summary>Blocks the loop for ever, to test that PID 1 notices it.</summary>
    internal void Freeze() => _manager.Loop.Post(static _ => Thread.Sleep(Timeout.Infinite), null);

    /// <summary>
    /// Stops all services: those that use others first, and the log service at the end. What still runs after 10 seconds is killed. The end of this process closes everything else.
    /// </summary>
    /// <param name="end">Why System ends. When the boot goes on, the log service does too until this process has ended, and does not write that the boot has ended.</param>
    internal Task StopAsync(SystemEnd end) => _manager.Loop.InvokeAsync(async () =>
    {
        _reporter.BeginEnd(end);

        // Somebody has seen that the machine does not start, so its next start is a new attempt. Without the disk, the panics would be lost.
        if (!_target.IsNormal && end is SystemEnd.Reboot or SystemEnd.PowerOff && !IsInMemory()) await _crashes.ConfirmBootAsync(s_confirmLimit);
        await _manager.StopAllAsync(_broker.GetPairs(), keepsLog: end is not (SystemEnd.Reboot or SystemEnd.PowerOff), CancellationToken.None);
    });

    // Whether what the services store is lost with the end of the machine.
    private static bool IsInMemory()
    {
        try
        {
            return new DriveInfo("/melody").DriveFormat == "tmpfs";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn($"The file system of /melody is not known: {exception.Message}");
            return true;
        }
    }

    /// <summary>On the loop.</summary>
    private void Start(string? target)
    {
        _broker.Provide<IServices>(new ServicesService(_manager, _broker, _settings, _generations, _target.IsNormal, End));
        if (_deployments is not null)
        {
            _broker.Provide<IDeploy>(_deployments);
            Log.Info("This is a development image: the paired PC can replace System and each service.");
        }
        _manager.Changed += () => _kept.CloseUnused(_manager.List());
        if (target is not null) _manager.StartTarget(target);
        _deployments?.Start();
        _reporter.Start();
        if (_link is not null) _ = ReceiveAsync(_link);
    }

    /// <summary>Stops everything, and then sends a message to PID 1.</summary>
    /// <param name="message">What PID 1 has to do.</param>
    /// <param name="by">Who asks for it.</param>
    private void End(SystemMessage message, string by)
    {
        Log.Info($"{by} has asked for: {message.ToString()}.");
        // Only the first end counts, so this is the generation of that one.
        if (message.Kind == SystemMessageKind.Restart) _nextGeneration ??= message.Generation;
        _end(message.Kind switch { SystemMessageKind.Restart => SystemEnd.Restart, SystemMessageKind.Reboot => SystemEnd.Reboot, _ => SystemEnd.PowerOff });
    }

    /// <summary>Reads what PID 1 asks for. On the loop.</summary>
    private async Task ReceiveAsync(SystemLink link)
    {
        try
        {
            using LoopWatch watch = _manager.Loop.Watch(link.Socket);
            for (EpollEvents events = default; ; events = await watch.WaitAsync(EpollEvents.In | EpollEvents.RdHup))
            {
                while (link.TryReceive(out SystemMessage message))
                {
                    if (message.Kind is not (SystemMessageKind.Stop or SystemMessageKind.Reboot or SystemMessageKind.PowerOff)) continue;
                    Log.Info($"PID 1 ends this process: {message.ToString()}.");
                    _end(message.Kind switch { SystemMessageKind.Reboot => SystemEnd.Reboot, SystemMessageKind.PowerOff => SystemEnd.PowerOff, _ => SystemEnd.Stop });
                }

                if ((events & (EpollEvents.RdHup | EpollEvents.Hup)) != 0) return;
            }
        }
        catch (Exception exception) when (exception is LinuxException or ObjectDisposedException)
        {
            // It still ends this process with a signal.
            Log.Error(exception, "The messages of PID 1 do not arrive any more.");
        }
    }

    /// <summary>Gets the name of the target that starts.</summary>
    /// <param name="config">The parameters of the kernel.</param>
    /// <param name="plan">The plan of the generation.</param>
    /// <param name="asked">What PID 1 asks for.</param>
    /// <returns>The name, or <see langword="null"/> when the image has not what PID 1 asks for. Then this process never gets ready, and PID 1 opens its console.</returns>
    internal static string? GetTarget(BootConfig config, BootPlan plan, BootTarget asked)
    {
        if (asked.Name is { } name)
        {
            if (plan.Targets.ContainsKey(name)) return name;
            Log.Error($"The image has no target '{name}', so no service starts.");
            return null;
        }

        if (!config.RawParameters.TryGetValue(TargetParameter, out string? target) || plan.Targets.ContainsKey(target)) return target ?? plan.DefaultTarget;
        Log.Error($"The image has no target '{target}', which {TargetParameter} names. It starts '{plan.DefaultTarget}'.");
        return plan.DefaultTarget;
    }

    private static void PrepareKernel(BootConfig config)
    {
        try
        {
            ProcessLimits.RaiseOpenFiles(MaxOpenFiles);
            ServiceNetwork.AllowLowPorts();
            LinuxProcess.SetHostName(Encoding.UTF8.GetBytes(config.MachineName)).ThrowIfError("sethostname"); // Each service starts with a copy of it.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LinuxException)
        {
            // Most services do not notice it.
            Log.Error(exception, "Some services may fail, because the kernel has refused a setting.");
        }
    }

    private void OpenPort()
    {
        if (MelodySystemHost.ResolveVirtioSerialDevicePath(RpcPortPath) is not { } path) return;
        try
        {
            var developer = new BrokerClient("melody.developer", 0, null);
            OwnedFd device = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec | OpenFlags.NonBlocking, resolve: ResolveFlags.NoMagicLinks)).ThrowIfError($"open {path}");
            _port = RpcPort.Start(device, (contract, major, end) => _manager.Loop.Post(_ => _broker.Open(developer, contract, major, end), null));
            Log.Info("A PC can call the services over the development port.");
        }
        catch (LinuxException exception)
        {
            Log.Error(exception, "No PC can call the services.");
        }
    }
}
