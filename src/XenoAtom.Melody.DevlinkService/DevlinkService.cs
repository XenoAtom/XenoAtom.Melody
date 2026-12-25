// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net.Sockets;
using System.Reflection;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// Lets the paired PCs in: each one can open every contract of the machine, send files, and connect with the process of a service. The server and the copies of messages run on the thread pool. They use this
/// service only through objects that every thread can use: <see cref="FileStore"/>, <see cref="MelodyClient.OpenTransportAsync(string, int, RelayedPc, CancellationToken)"/>, and a client of <see cref="IDeploy"/>.
/// </summary>
[MelodyService("melody.devlink", Start = ServiceStart.Boot)]
[UseStateDirectory]
[UseKernelRight(KernelRight.ReadPairing)]
[UseNetwork(Listen = [DevlinkServer.Port, MulticastDnsPort])]
[UseAllContracts]
[ServiceLimits(MemoryMiB = 256)]
internal sealed class DevlinkService(ServiceContext context, IDeploy? deploy, INetwork? network, IMachine? machine) : IDevlink, IServiceStart, IServiceStop
{
    private const int MaxOwnerLength = 200, MaxClaimMinutes = 60, MulticastDnsPort = 5353;

    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(1);

    private readonly SessionList _sessions = new(context.Time);

    private DevlinkSettings _settings = null!;
    private string _name = null!;
    private FileStore _files = null!;
    private PairedPcs? _pcs;
    private DevlinkServer? _server;
    private MachineAnnouncer? _announcer;
    private Task<DeviceAssembly[]> _assemblies = null!;
    private (string Owner, long Start, TimeSpan Duration)? _claim;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _settings = DevlinkSettings.Read(context);
        _name = _settings.MachineName;
        if (machine is not null) context.RunInBackground(stopping => FollowMachineAsync(machine, stopping));
        _assemblies = Task.Run(_settings.ReadAssemblies, cancellationToken);
        _files = await Task.Run(() => new FileStore(context.StateDirectory, context.Time), cancellationToken);
        if (_settings.Pairing is null)
        {
            // No failure of the service: it would end System, whose target needs this service, and nobody can reach the machine anyway.
            context.Log.Warn($"This machine is not paired with a PC, so nobody can reach it. A virtual machine gets the pairing from QEMU, with -fw_cfg name={PairingFile.FirmwareName}, and a real machine from the stick that 'melody usb' has made.");
            return;
        }

        _pcs = await Task.Run(() => new PairedPcs(context.StateDirectory, _settings.Pairing, context.Log), cancellationToken);
        var server = new DevlinkServer(_settings, _files, _pcs, _sessions, context.Melody.OpenTransportAsync, new TunnelServer(OpenTunnelAsync), context.Log);
        _server = server;
        await Task.Run(() => server.StartAsync(cancellationToken), cancellationToken);
        context.Log.Info($"{_pcs.List().Length switch { 1 => "The paired PC", int count => $"{count} paired PCs" }} can reach {_name} on port {server.EndPoint.Port}.");
        _settings.OnListening?.Invoke(server);
        if (network is null) return;

        MachineAnnouncer announcer = _announcer = new MachineAnnouncer(_name, _settings.Pairing, server.EndPoint.Port, GetVersion(), context.Log);
        context.RunInBackground(stopping => announcer.FollowNetworkAsync(network, context.Time, stopping));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.WhenAll(
        _announcer is { } announcer ? announcer.DisposeAsync().AsTask() : Task.CompletedTask,
        _server is { } server ? Task.Run(() => server.StopAsync(cancellationToken), cancellationToken) : Task.CompletedTask);

    public async Task<DeviceInfo> GetDeviceAsync(CancellationToken cancellationToken)
    {
        return new DeviceInfo(_name, GetVersion(), Environment.GetEnvironmentVariable("MELODY_GENERATION") ?? string.Empty, MelodySharedFrameworkInfo.DefaultFrameworkName,
            Path.GetFileName(_settings.FrameworkFolder), await _assemblies, GetTimeLeft() is { } left ? new DeviceClaim(true, _claim!.Value.Owner, left) : null) { Architecture = _settings.Architecture };
    }

    public Task<string[]> GetMissingFilesAsync(string[] hashes, CancellationToken cancellationToken) => Task.Run(() => _files.GetMissing(hashes), cancellationToken);

    public Task<OwnedFd> OpenFileAsync(string sha256, CancellationToken cancellationToken) => Task.Run(() => _files.Open(sha256), cancellationToken);

    public Task<DeviceClaim> ClaimAsync(string owner, int minutes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(owner) || owner.Length > MaxOwnerLength) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"The owner has to be a name of 1 to {MaxOwnerLength} characters.");
        if (minutes is < 1 or > MaxClaimMinutes) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"A claim lasts from 1 to {MaxClaimMinutes} minutes. Its owner can claim again.");
        if (GetTimeLeft() is not { } left || _claim!.Value.Owner == owner)
        {
            left = TimeSpan.FromMinutes(minutes);
            _claim = (owner, context.Time.GetTimestamp(), left);
        }
        return Task.FromResult(new DeviceClaim(_claim!.Value.Owner == owner, _claim.Value.Owner, left));
    }

    public Task ReleaseAsync(string owner, CancellationToken cancellationToken)
    {
        if (_claim?.Owner == owner) _claim = null;
        return Task.CompletedTask;
    }

    public IAsyncEnumerable<DevlinkSession[]> WatchSessionsAsync(CancellationToken cancellationToken) => _sessions.WatchAsync(cancellationToken);

    public Task<PairedPc[]> ListPcsAsync(CancellationToken cancellationToken) => Task.FromResult(_pcs?.List() ?? []);

    public Task AddPcAsync(string name, string key, CancellationToken cancellationToken) => Task.Run(() =>
    {
        if (GetPcs().Add(name, key)) context.Log.Info($"The PC '{name}' gets in now. Its key begins with {key[..12]}.");
    }, cancellationToken);

    public async Task RemovePcAsync(string name, CancellationToken cancellationToken)
    {
        string key = await Task.Run(() =>
        {
            string key = GetPcs().Remove(name);
            _sessions.Abort(key);
            context.Log.Info($"The PC '{name}' does not get in any more. Its key begins with {key[..12]}.");
            return key;
        }, cancellationToken);
        try
        {
            // The PC is out already, so this does not end with the one who has asked for it.
            await context.Melody.RemovePcAsync(key, context.Stopping);
        }
        catch (JsonRpcException exception)
        {
            context.Log.Warn($"System does not take back what the PC '{name}' has asked for: {exception.Message}");
        }
    }

    /// <summary>Uses each new name of the machine at once. While System does not tell it, the last known one counts.</summary>
    private async Task FollowMachineAsync(IMachine machine, CancellationToken stopping)
    {
        while (true)
        {
            try
            {
                await foreach (MachineState state in machine.WatchStateAsync(stopping))
                {
                    _name = state.Name;
                    if (_announcer is { } announcer) await announcer.RenameAsync(state.Name, stopping);
                }
            }
            catch (JsonRpcException exception)
            {
                context.Log.Debug($"The name of the machine is not known, so it stays {_name}: {exception.Message}");
            }
            await Task.Delay(s_retryDelay, context.Time, stopping);
        }
    }

    /// <summary>Opens a tunnel. The server calls it on the thread pool.</summary>
    private async Task<Socket> OpenTunnelAsync(TunnelRequest request, CancellationToken cancellationToken)
    {
        if (deploy is null) throw new JsonRpcException(JsonRpcErrorCodes.NotFound, "This machine has no melody.deploy, which opens the tunnels.");
        return _settings.OpenSocket(await deploy.OpenTunnelAsync(request, cancellationToken).ConfigureAwait(false));
    }

    private static string GetVersion() => typeof(MelodySharedFrameworkInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    private PairedPcs GetPcs() => _pcs ?? throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "This machine is not paired with a PC, so no other one can be added.");

    private TimeSpan? GetTimeLeft() => _claim is { } claim && claim.Duration - context.Time.GetElapsedTime(claim.Start) is var left && left > TimeSpan.Zero ? left : null;
}
