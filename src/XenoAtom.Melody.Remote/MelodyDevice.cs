// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>The settings of a <see cref="MelodyDevice"/>.</summary>
public sealed record MelodyDeviceOptions
{
    /// <summary>Gets how long a call waits, when its method does not say it. It includes the time until a machine that still boots answers. The default is 10 seconds.</summary>
    public TimeSpan Deadline { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets who changes something on the machine, for the people and agents who use it too. The default is the user and the computer.</summary>
    public string Owner { get; init; } = $"{Environment.UserName} on {Environment.MachineName}";

    /// <summary>Gets whether it takes the machine over when somebody else has claimed it, before it changes something.</summary>
    public bool IgnoresClaims { get; init; }

    /// <summary>Gets what tells why the machine will never answer, or <see langword="null"/> while it can. Without it, the end of the process of a virtual machine does.</summary>
    public Func<string?>? GetEnd { get; init; }

    /// <summary>Gets where the new address of the machine is remembered when the network has given it another one, or <see langword="null"/> to forget it.</summary>
    public DeviceStore? Store { get; init; }

    /// <summary>Gets how this PC reaches an address that a change of settings gives to the machine. A test has another port for each one.</summary>
    internal Func<IPAddress, KnownDevice?>? FindAt { get; init; }
}

/// <summary>
/// A machine, seen from the PC. It opens each contract with the key of this PC. When the connection breaks or the machine starts again, the next call connects again.
/// </summary>
/// <remarks>Any thread can use it. No descriptor can leave the machine: a call with one fails before it is sent.</remarks>
/// <example>
/// <code>
/// await using MelodyDevice device = await MelodyDevice.ConnectAsync("melody-vm");
/// IServices services = device.Open&lt;IServices&gt;();
/// </code>
/// </example>
public sealed partial class MelodyDevice : IAsyncDisposable
{
    /// <summary>For how long a tool claims the machine before it changes something.</summary>
    private const int ClaimMinutes = 10;

    private readonly PcKey _key;
    private readonly bool _ownsKey;
    private readonly DeviceLink _link;
    private readonly JsonRpcOptions _rpcOptions;
    private readonly MelodyDeviceOptions _options;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Contract, int Version), RemoteContract> _contracts = [];
    private bool _isDisposed;

    /// <summary>Creates the link to a machine. The first call connects.</summary>
    /// <param name="device">The machine.</param>
    /// <param name="key">The key of this PC. The caller disposes it after this object.</param>
    /// <param name="options">The settings, or <see langword="null"/> for the default ones.</param>
    public MelodyDevice(KnownDevice device, PcKey key, MelodyDeviceOptions? options = null) : this(device, key, options ?? new MelodyDeviceOptions(), FindFinder(device))
    {
    }

    private MelodyDevice(KnownDevice device, PcKey key, MelodyDeviceOptions options, DeviceFinder? finder)
    {
        ArgumentNullException.ThrowIfNull(key);
        _key = key;
        _options = options;
        _link = new DeviceLink(device, key, _options.GetEnd ?? GetEndOfVm, finder, _options.Store);
        _rpcOptions = new JsonRpcOptions { Deadline = _options.Deadline, IsTracingEnabled = false };
    }

    private MelodyDevice(KnownDevice device, PcKey key, MelodyDeviceOptions? options, bool ownsKey) : this(device, key, options) => _ownsKey = ownsKey;

    /// <summary>Gets what this PC knows about the machine. The address is the one where it was reached last.</summary>
    public KnownDevice Device => _link.Device;

    /// <summary>Gets the name of the machine.</summary>
    public string Name => Device.Name;

    /// <summary>Finds a machine that this PC knows. The first call connects.</summary>
    /// <param name="name">Its name, or <see langword="null"/> when only one machine runs.</param>
    /// <param name="options">The settings, or <see langword="null"/> for the default ones.</param>
    /// <returns>The machine.</returns>
    /// <exception cref="MelodyDeviceException">There is no such machine.</exception>
    public static MelodyDevice Create(string? name = null, MelodyDeviceOptions? options = null)
    {
        options ??= new MelodyDeviceOptions();
        DeviceStore store = options.Store ?? new DeviceStore();
        return new(store.Choose(name), PcKey.LoadOrCreate(), options with { Store = store }, ownsKey: true);
    }

    /// <summary>Connects with a machine that this PC knows, and waits until it answers.</summary>
    /// <param name="name">Its name, or <see langword="null"/> when only one machine runs.</param>
    /// <param name="options">The settings, or <see langword="null"/> for the default ones.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>The machine.</returns>
    /// <exception cref="MelodyDeviceException">There is no such machine, it does not answer, or it refuses this PC.</exception>
    public static async Task<MelodyDevice> ConnectAsync(string? name = null, MelodyDeviceOptions? options = null, CancellationToken cancellationToken = default)
    {
        MelodyDevice device = Create(name, options);
        try
        {
            await device.Open<IDevlink>().GetDeviceAsync(cancellationToken).ConfigureAwait(false);
            return device;
        }
        catch (JsonRpcException exception)
        {
            await device.DisposeAsync().ConfigureAwait(false);
            throw device.Explain(exception);
        }
        catch
        {
            await device.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Gets a client for a contract of the machine. This does not wait and connects nothing: the first call does.</summary>
    /// <typeparam name="T">The interface with the <c>[MelodyContract]</c>.</typeparam>
    /// <returns>The client. It needs no <c>Dispose</c>.</returns>
    public T Open<T>() where T : class
    {
        JsonRpcContractInfo<T> contract = JsonRpcContract<T>.Info;
        return contract.CreateClient(GetContract(contract.Name, contract.Version));
    }

    /// <summary>Gets a client for a contract whose interface this program does not have.</summary>
    /// <param name="contract">The name of the contract, such as <c>melody.time</c>.</param>
    /// <param name="version">Its major version.</param>
    /// <returns>The client.</returns>
    public JsonRpcDynamicClient OpenDynamic(string contract, int version = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(contract);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        return new JsonRpcDynamicClient(GetContract(contract, version));
    }

    /// <summary>Tells the other tools that this one changes something now, for ten minutes. Every method of this class that changes something does it.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the machine is claimed.</returns>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed it.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task ClaimAsync(CancellationToken cancellationToken = default) => ClaimAsync(isForced: false, cancellationToken);

    /// <summary>Claims the machine, also in the place of somebody else.</summary>
    /// <param name="isForced">Whether it takes the machine over from somebody else.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the machine is claimed.</returns>
    /// <exception cref="MelodyDeviceException">Somebody else has claimed it.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public async Task ClaimAsync(bool isForced, CancellationToken cancellationToken = default)
    {
        IDevlink devlink = Open<IDevlink>();
        DeviceClaim claim = await devlink.ClaimAsync(_options.Owner, ClaimMinutes, cancellationToken).ConfigureAwait(false);
        // A machine that loses its power ends no connection, so the first call on each old one fails. The claim is sent again then, but the change after it never is. The connection of the claim works, so
        // only an older one can be from before the loss.
        JsonRpcContractInfo<IDevlink> contract = JsonRpcContract<IDevlink>.Info;
        RenewConnections(GetContract(contract.Name, contract.Version).Begun);
        if (claim.IsGranted) return;
        if (isForced || _options.IgnoresClaims)
        {
            // Then the other one gets to know that it has lost the machine.
            await devlink.ReleaseAsync(claim.Owner, cancellationToken).ConfigureAwait(false);
            claim = await devlink.ClaimAsync(_options.Owner, ClaimMinutes, cancellationToken).ConfigureAwait(false);
            if (claim.IsGranted) return;
        }
        throw new MelodyDeviceException($"{Name} is used by {claim.Owner}, who has claimed it for {Math.Ceiling(claim.Left.TotalMinutes):0} more minutes. Nothing was changed.",
            "Wait until they have finished, which 'melody release' tells the machine at once, or use another machine. When nobody works with it anymore, do it again with '--force'.");
    }

    /// <summary>Tells the other tools that this one is done. Without it, the claim ends by itself.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the machine is free.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public Task ReleaseAsync(CancellationToken cancellationToken = default) => Open<IDevlink>().ReleaseAsync(_options.Owner, cancellationToken);

    /// <summary>
    /// Finds out whether the machine has a contract, after an error with <see cref="JsonRpcErrorCodes.NotFound"/>. This can mean that a service does not know what it was asked for, or that no service offers
    /// the contract, as on a machine with an older version of Melody.
    /// </summary>
    /// <param name="contract">The name of the contract, such as <c>melody.settings</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns><see langword="false"/> if the machine says that it has none. It is <see langword="true"/> when the machine does not answer, because the first error tells more then.</returns>
    public async Task<bool> HasContractAsync(string contract, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(contract);
        try
        {
            return (await Open<IServices>().ListContractsAsync(cancellationToken).ConfigureAwait(false)).Any(info => info.Name == contract);
        }
        catch (JsonRpcException)
        {
            return true;
        }
    }

    /// <summary>Makes an error of a call understandable: what failed, and what to do next.</summary>
    /// <param name="exception">What a call to this machine has thrown.</param>
    /// <returns>The exception for a person or an agent.</returns>
    public MelodyDeviceException Explain(JsonRpcException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        string at = $"{Device.Address}:{Device.Port}";
        string vmStart = $"Start it with 'melody vm start --device {Name}'.";
        return exception.Code switch
        {
            JsonRpcErrorCodes.DeadlineExceeded or JsonRpcErrorCodes.Unavailable when _link.LastFailure is { } failure => new MelodyDeviceException(
                $"{Name} does not answer at {at}: {failure}.",
                Device.Vm is null ? "Check that it runs and that its cable is connected. 'melody devices' shows the machines that this PC finds in its network." : $"It runs, so look at what it writes: 'melody vm console --device {Name}'.", exception),
            JsonRpcErrorCodes.WrongState when !Device.IsPossible => new MelodyDeviceException(exception.Message, vmStart, exception),
            JsonRpcErrorCodes.Denied when exception.Permission is null => new MelodyDeviceException(exception.Message,
                Device.Vm is null ? $"Pair it again. Until then 'melody devices' still shows {Name}." : $"Another program can use its port. Stop it and start it again: 'melody vm stop --device {Name}', then 'melody vm start --device {Name}'.", exception),
            JsonRpcErrorCodes.InternalError => new MelodyDeviceException(exception.Message, $"The log has the reason: 'melody logs --level error --device {Name}'{(exception.Reference is { } reference ? $", with the reference {reference}" : string.Empty)}.", exception),
            JsonRpcErrorCodes.NotFound or JsonRpcErrorCodes.MethodNotFound or JsonRpcErrorCodes.InvalidParams => new MelodyDeviceException(exception.Message,
                $"'melody contracts --device {Name}' lists the contracts of the machine, 'melody contracts <contract>' the methods of one, and 'melody services' the services.", exception),
            JsonRpcErrorCodes.Unavailable => new MelodyDeviceException(exception.InnerException is JsonRpcException { Message: { Length: > 0 } reason } ? $"{exception.Message} {reason}" : exception.Message,
                $"'melody services why <service>' tells why a service does not run, and 'melody services --device {Name}' shows the state of all.", exception),
            JsonRpcErrorCodes.DeadlineExceeded => new MelodyDeviceException($"{exception.Message} The machine answers, so the service is busy.", $"'melody services --device {Name}' shows its state.", exception),
            _ => new MelodyDeviceException(exception.Message, $"'melody services --device {Name}' shows what runs, and 'melody logs --device {Name}' the last messages.", exception),
        };
    }

    /// <summary>Closes all connections. A deployment that runs goes on.</summary>
    /// <returns>A task that ends when they are closed.</returns>
    public async ValueTask DisposeAsync()
    {
        RemoteContract[] contracts;
        lock (_gate)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            contracts = [.. _contracts.Values];
        }
        await Task.WhenAll(contracts.Select(static contract => contract.CloseAsync().AsTask())).ConfigureAwait(false);
        _link.Dispose();
        if (_ownsKey) _key.Dispose();
    }

    /// <summary>Gets what finds a machine in the network. A virtual machine has a port of this PC, and QEMU keeps it.</summary>
    private static DeviceFinder? FindFinder(KnownDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.Vm is null ? DeviceFinder.Default : null;
    }

    /// <summary>Gives up the connections that the machine can have forgotten without a word. Otherwise the next call of each contract would fail.</summary>
    /// <param name="before">Only those that have begun before this timestamp. The default is all.</param>
    private void RenewConnections(long before = long.MaxValue)
    {
        RemoteContract[] contracts;
        lock (_gate) contracts = [.. _contracts.Values];
        foreach (RemoteContract contract in contracts) contract.Renew(before);
    }

    private string? GetEndOfVm() => Device.IsPossible ? null : $"{Name} does not run: the process {Device.Vm!.ProcessId} of QEMU has ended.";

    private RemoteContract GetContract(string contract, int version)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            if (!_contracts.TryGetValue((contract, version), out RemoteContract? connection)) _contracts.Add((contract, version), connection = new RemoteContract(_link, contract, version, _rpcOptions));
            return connection;
        }
    }
}
