// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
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

    // Each connection of a service is one of them.
    private const int MaxOpenFiles = 65536;

    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly ServiceManager _manager;
    private readonly ConnectionBroker _broker;
    private readonly ServiceLogs _logs;
    private readonly LogReader _logReader;
    private readonly KeptDescriptors _kept = new();
    private RpcPort? _port;

    private SystemServices(BootPlan plan, ServicePolicy policy, LaunchSettings settings)
    {
        ServiceSockets sockets = new LinuxSockets();
        TimeProvider time = TimeProvider.System;
        var launcher = new LinuxServiceLauncher(settings, sockets);
        _manager = new ServiceManager(plan, policy, launcher, time, Random.Shared);
        _broker = new ConnectionBroker(_manager, sockets, time);
        var system = new SystemClient(_manager, _broker, sockets, time);
        _logs = new ServiceLogs(plan, _manager, system, sockets, time);
        _logReader = new LogReader(_manager, system, time);
        launcher.Attach(_manager, _broker, _logs, _kept);
    }

    /// <summary>Starts the target of the generation beside System.</summary>
    /// <param name="config">The parameters of the kernel.</param>
    /// <param name="generationId">The generation.</param>
    /// <returns>The services. They start in the background.</returns>
    /// <exception cref="IOException">A file of the generation cannot be read.</exception>
    /// <exception cref="InvalidDataException">A file of the generation is not valid.</exception>
    internal static async Task<SystemServices> StartAsync(BootConfig config, string generationId)
    {
        string folder = AppContext.BaseDirectory;
        var plan = new BootPlan { DefaultTarget = "none", Targets = new(StringComparer.Ordinal) { ["none"] = new() }, Services = [] };
        var policy = new ServicePolicy { Rules = [] };
        if (FindServices(folder, SystemUpdate.OpenGenerations()) is { } found)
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
        PrepareKernel();

        var services = new SystemServices(plan, policy, new LaunchSettings(folder, generationId, bootId, config.Mode == MelodyBootMode.Dev));
        await services._manager.Loop.InvokeAsync(() =>
        {
            services.Start(GetTarget(config, plan));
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

    /// <summary>Kills the log service, to test that it starts again.</summary>
    internal void KillLogService() => _manager.Loop.Post(static state => ((ServiceManager)state!).GetReadyProcess(ServiceStopOrder.LogService)?.Kill(), _manager);

    /// <summary>Stops all services: those that use others first, and the log service at the end. What still runs after a time is killed. The end of this process closes everything else.</summary>
    /// <param name="isBootOver">Whether the machine stops. Otherwise the log service goes on until this process has ended, and does not write that the boot has ended.</param>
    /// <param name="timeout">The time.</param>
    internal async Task StopAsync(bool isBootOver, TimeSpan timeout)
    {
        using var over = new CancellationTokenSource(timeout);
        await _manager.Loop.InvokeAsync(() => _manager.StopAllAsync(_broker.GetPairs(), keepsLog: !isBootOver, over.Token)).ConfigureAwait(false);
    }

    /// <summary>On the loop.</summary>
    private void Start(string target)
    {
        _broker.Provide<IServices>(new ServicesService(_manager, _broker, static (_, _) => throw new JsonRpcException(JsonRpcErrorCodes.Unavailable, "System cannot switch the machine off yet.")));
        _manager.Changed += () => _kept.CloseUnused(_manager.List());
        _manager.StartTarget(target);
    }

    private static string GetTarget(BootConfig config, BootPlan plan)
    {
        if (!config.RawParameters.TryGetValue(TargetParameter, out string? target) || plan.Targets.ContainsKey(target)) return target ?? plan.DefaultTarget;
        Log.Error($"The image has no target '{target}', which {TargetParameter} names. It starts '{plan.DefaultTarget}'.");
        return plan.DefaultTarget;
    }

    private static void PrepareKernel()
    {
        try
        {
            ProcessLimits.RaiseOpenFiles(MaxOpenFiles);
            ServiceNetwork.AllowLowPorts();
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
            OwnedFd device = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, System.Text.Encoding.UTF8.GetBytes(path), OpenHow.Create(OpenFlags.ReadWrite | OpenFlags.CloExec | OpenFlags.NonBlocking, resolve: ResolveFlags.NoMagicLinks)).ThrowIfError($"open {path}");
            _port = RpcPort.Start(device, (contract, major, end) => _manager.Loop.Post(_ => _broker.Open(developer, contract, major, end), null));
            Log.Info("A PC can call the services over the development port.");
        }
        catch (LinuxException exception)
        {
            Log.Error(exception, "No PC can call the services.");
        }
    }
}
