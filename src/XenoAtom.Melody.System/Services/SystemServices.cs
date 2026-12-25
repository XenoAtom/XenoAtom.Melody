// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The services of the machine: puts together the manager, the broker, the launcher and the logs, and starts the target.</summary>
/// <remarks>Any thread can use it.</remarks>
internal sealed class SystemServices
{
    /// <summary>The parameter of the kernel that replaces the default target.</summary>
    private const string TargetParameter = "melody.target";

    // Where the services keep their data.
    private const string StateRoot = "/melody/state";

    // Each connection of a service is one of them.
    private const int MaxOpenFiles = 65536;

    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly ServiceManager _manager;
    private readonly ConnectionBroker _broker;
    private readonly ServiceLogs _logs;
    private readonly ServiceCrashes _crashes;
    private readonly SystemClient _system;
    private readonly KeptDescriptors _kept = new();
    private readonly SystemReporter _reporter;
    // Changes what runs: the installed packages, and in a development image the paired PC.
    private readonly ChangeGate _gate;
    private readonly DeploymentManager _deployments;
    private readonly PackagesService _packages;
    private readonly SelfHostService? _selfHost;
    private readonly SystemLink? _link;
    private readonly MachineReport? _report;
    private readonly SettingsManager _settings;
    private readonly MachineService _machine;
    private readonly Action<SystemEnd, string?> _end;
    private readonly GenerationStore _generations;
    private readonly BootTarget _target;
    private LandlockDenialWatch? _denials;

    /// <summary>The plan belongs to the manager from then on.</summary>
    private SystemServices(BootPlan plan, ServicePolicy policy, MachineService machineService, LaunchSettings settings, GenerationStore generations, BootConfig config, BootTarget target, SystemCompiler? compiler, SystemLink? link, Action<SystemEnd, string?> end)
    {
        _link = link;
        _machine = machineService;
        _generations = generations;
        _target = target;
        // Whoever ends System may wait for a lock, and the loop goes on meanwhile.
        _end = (reason, nextGeneration) => Task.Run(() => end(reason, nextGeneration));
        ServiceSockets sockets = new LinuxSockets();
        TimeProvider time = TimeProvider.System;
        var launcher = new LinuxServiceLauncher(settings, sockets, machineService);
        var image = new DeploymentPlan(plan, policy, null);
        bool isStored = !IsInMemory();
        PackagePlan packages = ReadPackages(image, target, isStored, config.IsStrict);
        _manager = new ServiceManager(packages.Installed.Plan, packages.Installed.Policy, launcher, time, Random.Shared);
        _gate = new ChangeGate(_manager.Loop);
        _broker = new ConnectionBroker(_manager, sockets, time);
        _logs = new ServiceLogs(plan, _manager, _broker, sockets, time);
        _system = new SystemClient(_manager, _broker, sockets, time);
        _crashes = new ServiceCrashes(plan, _manager, _system, new LinuxCrashFiles(), time);

        // Before the reporter: what it hears about a failure, the deployment has written down for the next System.
        var storage = new DeploymentStorage(DeploymentStorage.ServicesFolder, MelodySharedFrameworkInfo.PersistentSharedFrameworksRoot, RootFileSystem.ImagePath + MelodySharedFrameworkInfo.DefaultSharedFrameworksRoot, generations);
        var machine = new LinuxDeploymentMachine(_system, message => End(message, SystemContracts.Provider));
        _deployments = new DeploymentManager(_manager, storage, machine, _gate, settings.GenerationId, DeploymentRecord.Folder, time, packages) { Refusal = DescribeRefusal(target) };
        _settings = new SettingsManager(_manager, _gate, _deployments.FindSettingsOwner, GetSettings(config), new SettingsStore(SettingsStore.Folder, time), EarlierSettings.FilePath, _manager.Loop.Time, machineService)
        {
            FindTrial = () => _packages!.FindTrialAsync(),
            Mode = GetSettingsMode(target, isStored),
        };
        _manager.GetSettings = _settings.GetForStartAsync;
        _deployments.FindDiagnosticsProblem = _settings.FindDiagnosticsProblemAsync;
        launcher.Attach(_manager, _broker, _logs, _crashes, _kept, _settings);
        _broker.PcRemoved += _settings.ExpireQuestionsOf;
        if (plan.IsDevelopment && compiler is not null) _selfHost = new SelfHostService(compiler, machine.OpenFileAsync, _gate, (generation, by) => End(new SystemMessage(SystemMessageKind.Restart, generation), by));
        _packages = new PackagesService(_deployments, _gate, image, new LinuxPackagesMachine(config, settings.GenerationId, generations, StateRoot, isStored, () => End(new SystemMessage(SystemMessageKind.Reboot), PackageLayout.UpdateService)),
            DescribePackagesRefusal(target, plan), config.IsStrict, SystemTestCrash.FindPackageStep(config, settings.GenerationId), _settings.DeleteAsync)
        {
            IsConfirmed = () => IsConfirmed,
            ExportSettings = () => _settings.ExportAsync(plan),
        };

        // The setup mode has no network, and what it does is on the screen.
        if (plan.Find(MachineReport.DevlinkService) is not null && config.Copy is { } copy && target.Disk is null)
            _report = new MachineReport(_manager, _system, machineService, new MachineReportHeader(settings.GenerationId, LinuxProcess.Uname().ThrowIfError("uname").Release, target.Reason, config.ReportDelay), report => MachineReport.Write(copy.EspPartition, report), time);

        TimeSpan confirmAfter = SystemTestCrash.NeverGetsReady(config, settings.GenerationId) ? Timeout.InfiniteTimeSpan : config.ConfirmPeriod;
        _reporter = new SystemReporter(_manager, Send, settings.GenerationId, confirmAfter, Task.WhenAll(_deployments.CanBeReady, _packages.CanBeReady), reason => _end(reason, null), time);
    }

    /// <summary>Tells why nothing can be deployed, or <see langword="null"/> in the normal system.</summary>
    /// <param name="target">What PID 1 asks for.</param>
    internal static string? DescribeRefusal(BootTarget target) => target.IsNormal
        ? null
        : $"Nothing can be deployed in the {target.Name} mode, because the System and the services of the read-only image run there. "
            + (target.Disk is { } disk ? $"The normal system starts when the disk '{disk}' is prepared." : $"The normal system does not run: {target.Reason} Restart the machine to try it again.");

    /// <summary>Tells why no package runs, or <see langword="null"/> in the normal system.</summary>
    /// <param name="target">What PID 1 asks for.</param>
    /// <param name="plan">The plan of the image.</param>
    internal static string? DescribePackagesRefusal(BootTarget target, BootPlan plan) =>
        plan.Find(PackageLayout.UpdateService) is null ? $"The image has no {PackageLayout.UpdateService}, so no package runs: nobody could take one back."
        : target.IsNormal ? null
        : $"No package runs in the {target.Name} mode, because only the services of the read-only image run there. Start the machine normally to change the packages.";

    /// <summary>
    /// Puts the installed packages beside the services of the image, as far as they fit. A set that cannot be read leaves only the image: the machine has to start. Packages only run in the normal
    /// system, from the disk.
    /// </summary>
    private static PackagePlan ReadPackages(DeploymentPlan image, BootTarget target, bool isStored, bool isStrict)
    {
        if (!isStored || DescribePackagesRefusal(target, image.Plan) is not null) return PackagePlan.FromImage(image);
        string folder = $"{StateRoot}/{PackageLayout.UpdateService}";
        try
        {
            PackageSet set = PackagePlan.ReadCurrentSet(folder);
            if (set.Number == 0) return PackagePlan.FromImage(image);
            PackagePlan packages = PackagePlan.Create(image, set, entry => PackagePlan.ReadFiles(folder, entry), isStrict, assumeAccepted: null);
            Log.Info($"The set {set.Number} of installed packages runs with {set.Packages.Length - packages.LeftOut.Length} of its {set.Packages.Length} packages.");
            foreach (LeftOutPackage package in packages.LeftOut) Log.Warn($"The package {package.Id} does not run: {package.Reason}");
            return packages;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or LinuxException)
        {
            Log.Error(exception, "The installed packages cannot be read, so only the services of the image run. melody.update tries again.");
            return PackagePlan.FromImage(image);
        }
    }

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
    /// <param name="compiler">Compiles System on the machine, or <see langword="null"/>.</param>
    /// <param name="link">The link to PID 1, or <see langword="null"/> without PID 1.</param>
    /// <param name="end">Ends System, when PID 1, a service or a caller asks for it, or when the target cannot work. The second value is the generation that starts after <see cref="SystemEnd.Restart"/>. It is called from any thread, also more than once.</param>
    /// <returns>The services. They start in the background.</returns>
    /// <exception cref="IOException">A file of the generation cannot be read.</exception>
    /// <exception cref="InvalidDataException">A file of the generation is not valid.</exception>
    internal static async Task<SystemServices> StartAsync(BootConfig config, string generationId, BootTarget target, SystemCompiler? compiler, SystemLink? link, Action<SystemEnd, string?> end)
    {
        string folder = AppContext.BaseDirectory;
        var plan = new BootPlan { DefaultTarget = "none", Targets = new(StringComparer.Ordinal) { ["none"] = new() }, Services = [] };
        var policy = new ServicePolicy { Rules = [] };
        GenerationStore generations = SystemGenerations.Open();
        string? servicesFolder = FindServices(folder, generations);
        if (servicesFolder is not null)
        {
            folder = servicesFolder;
            plan = BootPlan.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, BootPlan.FileName)).ConfigureAwait(false));
            policy = ServicePolicy.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, ServicePolicy.FileName)).ConfigureAwait(false));
        }
        else
        {
            Log.Error("Neither this generation nor the image has services, so nothing stores the log.");
        }

        string bootId = (await File.ReadAllTextAsync("/proc/sys/kernel/random/boot_id").ConfigureAwait(false)).Trim();
        PrepareKernel();
        if (plan.IsDevelopment) LinuxDeploymentMachine.MountServicesFolder();
        if (plan.IsDevelopment && config.Copy is { } copy) PairingImport.Run(copy.EspPartition, isStored: !IsInMemory()); // Before melody.devlink reads the pairing.
        if (config.Copy is { } own && CanImportSettings(target, isStored: !IsInMemory(), hasPlan: servicesFolder is not null))
            SettingsTransfer.Import(own.EspPartition, new SettingsStore(SettingsStore.Folder, TimeProvider.System), plan);
        foreach (string parameter in config.IgnoredParameters) Log.Warn($"The kernel parameter '{parameter}' has no effect, because it is not valid.");

        var machine = new MachineService(ReadPairedName(), MachineService.ZonesFolder, MachineService.SetHostName);
        var services = new SystemServices(plan, policy, machine, new LaunchSettings(folder, generationId, bootId, config.Mode == MelodyBootMode.Dev), generations, config, target, compiler, link, end);
        await services._manager.Loop.InvokeAsync(async () =>
        {
            await services._settings.StartSystemAsync();
            services.Start(GetTarget(config, plan, target));
        }).ConfigureAwait(false);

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

    private static SettingsMode GetSettingsMode(BootTarget target, bool isStored) =>
        target.Disk is not null || !isStored ? SettingsMode.InMemory : target.IsNormal ? SettingsMode.Normal : SettingsMode.Rescue;

    /// <summary>Without the boot plan, the empty fallback plan would discard the settings of every service as unknown.</summary>
    internal static bool CanImportSettings(BootTarget target, bool isStored, bool hasPlan) => hasPlan && GetSettingsMode(target, isStored) == SettingsMode.Normal;

    /// <summary>Gets the settings on the kernel command line. An explicit <c>melody.name</c> takes precedence over <c>melody.set</c>.</summary>
    /// <param name="config">The parameters of the kernel.</param>
    internal static IEnumerable<BootSetting> GetSettings(BootConfig config) =>
        config.MachineName is { } name ? config.Settings.Append(new BootSetting(MachineService.Group, MachineService.NameSetting, name)) : config.Settings;

    /// <summary>Gets the name that the machine has got from its PC, or <see langword="null"/>. The machine has to start without it too.</summary>
    private static string? ReadPairedName()
    {
        try
        {
            return KernelRights.ReadPairing() is { } pairing ? Services.Devlink.PairingFile.Parse(pairing).Name : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or LinuxException)
        {
            Log.Warn($"The pairing of the machine cannot be read, so the machine does not get its name from there: {exception.Message}");
            return null;
        }
    }

    /// <summary>Creates what prepares the disk of the machine.</summary>
    /// <param name="config">The parameters of the kernel.</param>
    internal SetupRunner CreateSetup(BootConfig config) => new(_manager, _system, config, TimeProvider.System, _gate);

    /// <summary>Starts a generation that the machine has compiled by itself, after the change that runs. From any thread.</summary>
    internal void StartCompiledGeneration(string generation) => _manager.Loop.Post(_ =>
    {
        if (_gate.Busy is not null) Log.Info($"The generation '{generation}' is compiled. It starts when nothing else changes the machine.");
        _gate.WhenOpen(() =>
        {
            _gate.BeginEnd();
            _end(SystemEnd.Restart, generation);
        });
    }, null);

    /// <summary>Gets whether PID 1 knows that the generation works.</summary>
    internal bool IsConfirmed => _reporter.IsReadySent;

    /// <summary>Kills the services that System itself needs, to test that nothing is lost until they run again.</summary>
    internal void KillServices() => _manager.Loop.Post(static state =>
    {
        foreach (string service in (ReadOnlySpan<string>)[ServiceStopOrder.LogService, ServiceCrashes.CrashService, "melody.devices"]) ((ServiceManager)state!).GetReadyProcess(service)?.Kill();
    }, _manager);

    /// <summary>Sends a signal to the process of a service, to test what happens when it dies or hangs.</summary>
    /// <param name="service">The id of the service, or <c>melody.system</c> for this process.</param>
    /// <param name="signal">The number of the signal.</param>
    internal void SendSignal(string service, int signal) => _manager.Loop.Post(_ =>
    {
        LinuxError error = FindProcess(service) is { } id ? Send(id, signal) : LinuxError.NoSuchProcess;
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

    /// <summary>Logs what the process of a service has used, for a test that measures it.</summary>
    /// <param name="service">The id of the service, or <c>melody.system</c> for this process.</param>
    internal void LogUsage(string service) => _manager.Loop.Post(_ =>
    {
        int? processId = FindProcess(service);
        try
        {
            Log.Info(processId is { } id ? $"{service} has used: {ProcessUsage.Read(id).ToString()}." : $"{service} does not run, so it uses nothing.");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"What {service} has used is not known: {exception.Message}");
        }
    }, null);

    private int? FindProcess(string service) => service == "melody.system" ? Environment.ProcessId : Array.Find(_manager.List(), status => status.Id == service)?.ProcessId;

    /// <summary>Blocks the loop for ever, to test that PID 1 notices it.</summary>
    internal void Freeze() => _manager.Loop.Post(static _ => Thread.Sleep(Timeout.Infinite), null);

    /// <summary>
    /// Stops all services: those that use others first, and at the end the crash service, when it has everything, and the log service. What still runs after 10 seconds is killed. The end of this process closes everything else.
    /// </summary>
    /// <param name="end">Why System ends. When the boot goes on, the log service does too until this process has ended, and does not write that the boot has ended.</param>
    internal Task StopAsync(SystemEnd end) => _manager.Loop.InvokeAsync(async () =>
    {
        _gate.BeginEnd();
        _reporter.BeginEnd(end);

        // Somebody has seen that the machine does not start, so its next start is a new attempt. Without the disk, the panics would be lost.
        if (!_target.IsNormal && end is SystemEnd.Reboot or SystemEnd.PowerOff && !IsInMemory()) _crashes.ConfirmBoot();
        await _manager.StopAllAsync(_broker.GetPairs(), keepsLog: end is not (SystemEnd.Reboot or SystemEnd.PowerOff), CancellationToken.None);
        _denials?.Dispose();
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
        _broker.Provide<IServices>(new ServicesService(_manager, _broker, _settings, _gate, id => ServicesService.FindGeneration(_generations, id), _target.IsNormal, End)
        {
            FindLeftOut = id => Array.Find(_deployments.Packages.LeftOut, package => package.Id == id)?.Reason,
        });
        _broker.Provide<IPackages>(_packages);
        _broker.Provide<ISettings>(_settings);
        _broker.Provide<IMachine>(_machine);
        if (_manager.Plan.IsDevelopment)
        {
            _broker.Provide<IDeploy>(_deployments);
            Log.Info("This is a development image: the paired PC can replace System and each service.");
        }
        if (_selfHost is not null) _broker.Provide<ISelfHost>(_selfHost);
        _kept.Follow(_manager, _gate, service => _deployments.IsReplacing(service) || _settings.IsReplacing(service));
        _denials = LandlockDenialWatch.Start(_manager.Loop);
        if (target is not null) _manager.StartTarget(target);
        _deployments.Start();
        _reporter.Start();
        if (_report is not null) _ = _report.RunAsync();
        if (_link is not null) _ = ReceiveAsync(_link);
    }

    /// <summary>Stops everything, and then sends a message to PID 1.</summary>
    /// <param name="message">What PID 1 has to do.</param>
    /// <param name="by">Who asks for it.</param>
    private void End(SystemMessage message, string by)
    {
        // The request runs on another thread. Until it arrives, the loop can still receive calls.
        _gate.BeginEnd();
        Log.Info($"{by} has asked for: {message.ToString()}.");
        _end(message.Kind switch { SystemMessageKind.Restart => SystemEnd.Restart, SystemMessageKind.Reboot => SystemEnd.Reboot, _ => SystemEnd.PowerOff }, message.Generation);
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
                    _end(message.Kind switch { SystemMessageKind.Reboot => SystemEnd.Reboot, SystemMessageKind.PowerOff => SystemEnd.PowerOff, _ => SystemEnd.Stop }, null);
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

    /// <summary>Changes the settings of the kernel that the services need. One that the kernel refuses is only logged, because most services do not notice it.</summary>
    internal static void PrepareKernel()
    {
        Set("number of open files", static () => ProcessLimits.RaiseOpenFiles(MaxOpenFiles));
        Set("first port for everybody", ServiceNetwork.AllowLowPorts);
        Set("largest send buffer", ServiceNetwork.LimitSendBuffers);

        static void Set(string name, Action set)
        {
            try
            {
                set();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or LinuxException)
            {
                Log.Error(exception, $"The kernel has refused a setting, so some services may fail: {name}.");
            }
        }
    }
}
