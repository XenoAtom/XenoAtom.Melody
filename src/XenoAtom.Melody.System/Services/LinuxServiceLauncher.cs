// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Stopwatch = System.Diagnostics.Stopwatch;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Services.Control;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What <see cref="LinuxServiceLauncher"/> knows about the machine.</summary>

/// <param name="Folder">The folder of the generation, to which the paths in the plan are relative.</param>
/// <param name="GenerationId">The generation.</param>
/// <param name="BootId">The number that the kernel gave to this boot.</param>
/// <param name="IsDevelopment">Whether services should help to find mistakes.</param>
internal sealed record LaunchSettings(string Folder, string GenerationId, string BootId, bool IsDevelopment);

/// <summary>Starts each process of a service in a sandbox of its own, with exactly the rights that the image grants.</summary>
internal sealed class LinuxServiceLauncher(LaunchSettings settings, ServiceSockets sockets) : IServiceLauncher
{
    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly ComponentSupervisor _supervisor = new();
    private ServiceManager _manager = null!;
    private ConnectionBroker _broker = null!;
    private ServiceLogs _logs = null!;
    private ServiceCrashes _crashes = null!;
    private KeptDescriptors _kept = null!;
    private ServiceSettings _serviceSettings = null!;

    /// <summary>Tells the launcher to whom the processes talk. It must be called before the first start, and cannot be part of the constructor, because the manager needs the launcher.</summary>
    internal void Attach(ServiceManager manager, ConnectionBroker broker, ServiceLogs logs, ServiceCrashes crashes, KeptDescriptors kept, ServiceSettings serviceSettings)
    {
        _manager = manager;
        _broker = broker;
        _logs = logs;
        _crashes = crashes;
        _kept = kept;
        _serviceSettings = serviceSettings;
    }

    // The one of System, which an installed package runs with too.
    private static readonly Lazy<string?> s_frameworkVersion = new(static () => FindFrameworkVersion((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")));

    /// <summary>Finds the version of the shared framework among the assemblies that this process loads: <c>…/XenoAtom.Melody.App/&lt;version&gt;/…</c>.</summary>
    /// <param name="assemblies">The paths of the assemblies, separated as in <c>TRUSTED_PLATFORM_ASSEMBLIES</c>.</param>
    /// <returns>The version, or <see langword="null"/> without the framework.</returns>
    internal static string? FindFrameworkVersion(string? assemblies)
    {
        const string name = $"/{MelodySharedFrameworkInfo.DefaultFrameworkName}/";
        string? assembly = Array.Find((assemblies ?? string.Empty).Split(Path.PathSeparator), static path => path.Replace('\\', '/').Contains(name, StringComparison.Ordinal));
        return assembly is null ? null : Path.GetFileName(Path.GetDirectoryName(assembly));
    }

    /// <inheritdoc />
    public Task PrepareAsync(ServiceEntry service)
    {
        (_, ServiceRights rights) = GetRights(service);
        string path = $"{_supervisor.StateRoot}/{service.Id}";
        if (!rights.State || StateOwner.FindOtherOwner(path, rights.UserId) is not { } owner) return Task.CompletedTask;

        // The user of the id has changed. The data stays the one of the service, and a tree of many files must not hold the loop.
        return Task.Run(() =>
        {
            long started = Stopwatch.GetTimestamp();
            long changed;
            try
            {
                changed = StateOwner.GiveTo(path, rights.UserId);
            }
            catch (Exception exception) when (exception is LinuxException or IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Its data in {path} belongs to the user {owner}, and cannot be given to its user {rights.UserId}: {exception.Message}", exception);
            }
            Log.Info($"The data of {service.Id} belonged to the user {owner}. {changed} files and folders now belong to its user {rights.UserId}, after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms.");
        });
    }

    /// <inheritdoc />
    public IServiceProcess Launch(ServiceEntry service, int attempt, DevelopmentLaunch? development)
    {
        (ServiceRule rule, ServiceRights rights) = GetRights(service);
        NamedDescriptor[] opened = [];
        ServiceLogs.ProcessLog? log = null;
        ServiceControl? control = null;
        OwnedFd? controlEnd = null;
        SupervisedProcess? process = null;
        try
        {
            opened = [.. KernelRights.OpenDescriptors(rights.Kernel).Select(static item => new NamedDescriptor(item.Name, item.Descriptor))];
            log = _logs.Open(service);
            (IJsonRpcTransport own, controlEnd) = sockets.CreatePair(_manager.Loop, ServicePlatform.GetMaxAttachments(JsonRpcContract<IMelodySystem>.Info));
            control = new ServiceControl(new BrokerClient(service.Id, rights), [.. opened.Select(static item => item.Name)], own, _manager, _broker, _kept, development is not null);

            // PID 1 waits for the log service, so that it stores the last messages of System. No other service may stay when System is gone. The number is always the same,
            // because then the start also removes what is left of the process before.
            bool isLast = service.Id == ServiceStopOrder.LogService;
            process = _supervisor.StartService(new ServiceLaunchSpec
            {
                Id = service.Id,
                Folder = service.Path[0] == '/' ? service.Path : $"{settings.Folder.TrimEnd('/')}/{service.Path}",
                Entry = service.Manifest.Entry,
                FrameworkVersion = rule.Signer == ServiceRule.ImageSigner ? null : s_frameworkVersion.Value,
                Rights = rights,
                Control = controlEnd,
                Log = log?.Write,
                WritesErrorsToKernelLog = isLast,
                Group = isLast ? $"{service.Id}-0" : $"system/{service.Id}",
                OutlivesParent = isLast,
                Environment = new Dictionary<string, string> { ["MELODY_GENERATION"] = settings.GenerationId, ["MELODY_BOOT_ID"] = settings.BootId },
                Development = development,
            });
            log?.Start(process.Pid);

            var info = new StartInfo(service.Id, service.Manifest.Version, settings.IsDevelopment, rights.State ? $"{_supervisor.StateRoot}/{service.Id}" : null,
                [.. rights.Contracts.Select(static right => MelodyClient.GetWireName(right.Contract, right.Major))], [.. opened, .. _kept.GetForStart(service.Id, development is not null)])
            {
                Settings = _serviceSettings.Get(service.Id),
                ImageTime = _manager.Plan.ImageTime,
            };
            return new ServiceProcess(_manager.Loop, process, control, info, opened, log, _crashes);
        }
        catch
        {
            control?.Dispose();
            process?.Dispose();
            log?.Dispose();
            foreach (NamedDescriptor item in opened) item.Descriptor.Dispose();
            throw;
        }
        finally
        {
            // The process has its own copy. It sees the end of System only when no other one is left.
            controlEnd?.Dispose();
        }
    }

    /// <summary>Gets the grant of a service, and what it gets with it in the plan of now.</summary>
    private (ServiceRule Rule, ServiceRights Rights) GetRights(ServiceEntry service)
    {
        ServiceRule rule = _manager.Policy.Find(service.Id) ?? throw new InvalidOperationException($"The image has no grant for {service.Id}.");
        return (rule, ServiceRights.Compute(_manager.Plan, service.Manifest, rule));
    }

    private sealed class ServiceProcess : IServiceProcess
    {
        private static readonly TimeSpan s_pollInterval = TimeSpan.FromMilliseconds(100);

        private readonly ServiceLoop _loop;
        private readonly SupervisedProcess _process;
        private readonly ServiceControl _control;
        private readonly NamedDescriptor[] _opened;
        private readonly ServiceLogs.ProcessLog? _log;
        private readonly ServiceCrashes _crashes;
        private readonly LinuxDevelopmentAccess? _development;

        internal ServiceProcess(ServiceLoop loop, SupervisedProcess process, ServiceControl control, StartInfo startInfo, NamedDescriptor[] opened, ServiceLogs.ProcessLog? log, ServiceCrashes crashes)
        {
            _loop = loop;
            _process = process;
            _control = control;
            _opened = opened;
            _log = log;
            _crashes = crashes;
            StartInfo = startInfo;
            if (process.SandboxAccess is { } access) _development = new LinuxDevelopmentAccess(loop, access, process.Pid, ServiceManager.StartTimeout);
            Ended = WaitForEndAsync();
        }

        public int ProcessId => _process.Pid;

        public StartInfo StartInfo { get; }

        public IMelodyProcess Control => _control.Process;

        public Task<string?> Disconnected => _control.Disconnected;

        public Task<ServiceExit> Ended { get; }

        public IDevelopmentAccess? Development => _development;

        public void Abort() => _process.Abort();

        public void Kill() => _process.KillGroup();

        public void Dispose()
        {
            _development?.Dispose();
            _control.Dispose();
            _log?.Dispose();
            foreach (NamedDescriptor item in _opened) item.Descriptor.Dispose();
            _process.Dispose();
        }

        private async Task<ServiceExit> WaitForEndAsync()
        {
            while (true)
            {
                try
                {
                    using (LoopWatch watch = _loop.Watch(_process.PidFdHandle!))
                    {
                        if (!_process.TryPollExit(out _)) await watch.WaitAsync(EpollEvents.In);
                    }
                    if (_process.TryPollExit(out ProcessExitStatus status))
                    {
                        var exit = status.Signal == 0 ? new ServiceExit(status.ExitCode, null) : new ServiceExit(null, status.Signal, status.Signal == 9 && _process.HasUsedAllMemory());
                        _crashes.Add(StartInfo.Id, ProcessId, exit, _process.TakeReportFolder());
                        return exit;
                    }
                }
                catch (LinuxException)
                {
                    // The kernel watches no more descriptors. Nobody else would see the end, so ask again.
                }
                await Task.Delay(s_pollInterval, _loop.Time);
            }
        }
    }
}
