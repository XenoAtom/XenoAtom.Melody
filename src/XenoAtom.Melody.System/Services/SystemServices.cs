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
internal sealed class SystemServices : IAsyncDisposable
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

    private SystemServices(LaunchSettings settings)
    {
        ServiceSockets sockets = new LinuxSockets();
        TimeProvider time = TimeProvider.System;
        var launcher = new LinuxServiceLauncher(settings, sockets);
        _manager = new ServiceManager(settings.Plan, launcher, time, Random.Shared);
        _broker = new ConnectionBroker(settings.Plan, _manager, sockets, time);
        var system = new SystemClient(_manager, _broker, sockets, time);
        _logs = new ServiceLogs(settings.Plan, _manager, system, sockets, time);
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
        BootPlan plan = BootPlan.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, BootPlan.FileName)).ConfigureAwait(false));
        ServicePolicy policy = ServicePolicy.Parse(await File.ReadAllBytesAsync(Path.Combine(folder, ServicePolicy.FileName)).ConfigureAwait(false));
        string bootId = (await File.ReadAllTextAsync("/proc/sys/kernel/random/boot_id").ConfigureAwait(false)).Trim();
        PrepareKernel();

        var services = new SystemServices(new LaunchSettings(plan, policy, folder, generationId, bootId, config.Mode == MelodyBootMode.Dev));
        await services._manager.Loop.InvokeAsync(() =>
        {
            services.Start(GetTarget(config, plan));
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        if (config.DevChannelEnabled) services.OpenPort();
        return services;
    }

    /// <summary>Reads the log as text. See <see cref="LogReader.ReadAsync"/>.</summary>
    internal Task<string> ReadLogAsync(int boot, bool warningsOnly, int count, CancellationToken cancellationToken) => _logReader.ReadAsync(boot, warningsOnly, count, cancellationToken);

    /// <summary>Kills the log service, to test that it starts again.</summary>
    internal void KillLogService() => _manager.Loop.Post(static state => ((ServiceManager)state!).GetReadyProcess(ServiceStopOrder.LogService)?.Kill(), _manager);

    /// <summary>Stops all services: those that use others first, and the log service at the end. What still runs after a time is killed.</summary>
    /// <param name="timeout">The time.</param>
    internal async Task StopAsync(TimeSpan timeout)
    {
        using var over = new CancellationTokenSource(timeout);
        await _manager.Loop.InvokeAsync(() => _manager.StopAllAsync(_broker.GetPairs(), over.Token)).ConfigureAwait(false);
    }

    /// <summary>Kills all services that still run, and ends all connections.</summary>
    public async ValueTask DisposeAsync()
    {
        _port?.Dispose();
        await _manager.Loop.InvokeAsync(() =>
        {
            _broker.Dispose();
            _logs.Dispose();
            _kept.Dispose();
            return Task.CompletedTask;
        }).ConfigureAwait(false);
        await _manager.DisposeAsync().ConfigureAwait(false);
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
