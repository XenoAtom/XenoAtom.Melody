// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;
using XenoAtom.Linux;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// Lets the paired PC in: it can open every contract of the machine and send files. The server and the copies of messages run on the thread pool. They use this service only through two objects
/// that every thread can use: <see cref="FileStore"/>, and <see cref="MelodyClient.OpenTransportAsync"/>.
/// </summary>
[MelodyService("melody.devlink", Start = ServiceStart.Boot)]
[UseStateDirectory]
[UseKernelRight(KernelRight.ReadPairing)]
[UseNetwork(Listen = [DevlinkServer.Port])]
[UseAllContracts]
[ServiceLimits(MemoryMiB = 256)]
internal sealed class DevlinkService(ServiceContext context) : IDevlink, IServiceStart, IServiceStop
{
    private const int MaxOwnerLength = 200, MaxClaimMinutes = 60;

    private DevlinkSettings _settings = null!;
    private FileStore _files = null!;
    private DevlinkServer _server = null!;
    private Task<DeviceAssembly[]> _assemblies = null!;
    private (string Owner, long Start, TimeSpan Duration)? _claim;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _settings = DevlinkSettings.Read(context);
        _assemblies = Task.Run(_settings.ReadAssemblies, cancellationToken);
        _files = await Task.Run(() => new FileStore(context.StateDirectory, context.Time), cancellationToken);
        _server = new DevlinkServer(_settings, _files, context.Melody.OpenTransportAsync, context.Log);
        await Task.Run(() => _server.StartAsync(cancellationToken), cancellationToken);
        context.Log.Info($"The paired PC can reach {_settings.Pairing.Name} on port {_server.EndPoint.Port}.");
        _settings.OnListening?.Invoke(_server);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.Run(() => _server.StopAsync(cancellationToken), cancellationToken);

    public async Task<DeviceInfo> GetDeviceAsync(CancellationToken cancellationToken)
    {
        string version = typeof(MelodySharedFrameworkInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        return new DeviceInfo(_settings.Pairing.Name, version, Environment.GetEnvironmentVariable("MELODY_GENERATION") ?? string.Empty, MelodySharedFrameworkInfo.DefaultFrameworkName,
            Path.GetFileName(_settings.FrameworkFolder), await _assemblies, GetTimeLeft() is { } left ? new DeviceClaim(true, _claim!.Value.Owner, left) : null);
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

    private TimeSpan? GetTimeLeft() => _claim is { } claim && claim.Duration - context.Time.GetElapsedTime(claim.Start) is var left && left > TimeSpan.Zero ? left : null;
}
