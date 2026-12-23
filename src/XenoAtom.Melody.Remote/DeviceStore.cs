// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Qmp;

namespace XenoAtom.Melody.Remote;

/// <summary>A machine that is paired with this PC, and where it can be reached.</summary>
public sealed record KnownDevice
{
    /// <summary>The port of a real machine. A virtual one has a free port of the PC.</summary>
    public const int DefaultPort = 7700;

    /// <summary>Gets the name, such as <c>melody-vm</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the address or the name of the host.</summary>
    public required string Address { get; init; }

    /// <summary>Gets the port.</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>Gets the <see cref="PublicKeyHash"/> of the machine. Another computer at this address is refused.</summary>
    public required string MachineKey { get; init; }

    /// <summary>Gets what QEMU has started, or <see langword="null"/> for a real machine.</summary>
    public VirtualMachine? Vm { get; init; }

    /// <summary>Gets the stopped machine displaced by a launcher's reservation, so an interrupted start does not lose its launch settings.</summary>
    [JsonInclude]
    internal KnownDevice? BeforeStart { get; init; }

    /// <summary>Gets whether it can be asked for: a virtual machine runs. For a real one only a connection can tell.</summary>
    [JsonIgnore]
    public bool IsPossible => Vm is null || Vm.IsRunning;
}

/// <summary>A virtual machine that was started on this PC.</summary>
public sealed record VirtualMachine
{
    /// <summary>Gets the process of QEMU.</summary>
    public required int ProcessId { get; init; }

    /// <summary>Gets when it was started. Another process can have the same number later.</summary>
    public required DateTimeOffset Started { get; init; }

    /// <summary>Gets the address of the control port of QEMU, such as <c>127.0.0.1:4444</c>, or the path of its socket. It is <see langword="null"/> when it has none.</summary>
    public string? Qmp { get; init; }

    /// <summary>Gets the folder with its disk and its files.</summary>
    public required string Folder { get; init; }

    /// <summary>Gets the file to which it writes its console, or <see langword="null"/> when it writes none.</summary>
    public string? Console { get; init; }

    /// <summary>Gets the program of QEMU, to start it again, or <see langword="null"/> when this is not possible.</summary>
    public string? Program { get; init; }

    /// <summary>Gets the arguments of <see cref="Program"/>.</summary>
    public string[] Arguments { get; init; } = [];

    /// <summary>Gets whether the process still runs.</summary>
    [JsonIgnore]
    public bool IsRunning
    {
        get
        {
            try
            {
                using Process process = Process.GetProcessById(ProcessId);
                // The clock of a process has other digits than the file.
                return !process.HasExited && (process.StartTime.ToUniversalTime() - Started.UtcDateTime).Duration() < TimeSpan.FromSeconds(1);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false; // It does not exist, or belongs to somebody else.
            }
        }
    }

    /// <summary>
    /// Presses the power button until the machine has switched itself off: its services end first, and its disk has everything. It presses again every second, because nobody reads the button while
    /// the machine starts.
    /// </summary>
    /// <param name="timeout">How long it tries.</param>
    /// <param name="cancellationToken">Stops to wait. A button that was pressed still has its effect.</param>
    /// <returns>Whether the machine has ended. One that hangs still runs, and so does one whose control port another program uses all the time.</returns>
    public async Task<bool> SwitchOffAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        long start = TimeProvider.System.GetTimestamp();
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        time.CancelAfter(timeout);
        try
        {
            await using QmpClient qmp = await ConnectQmpAsync(time.Token).ConfigureAwait(false);
            do await qmp.SystemPowerdownAsync(time.Token).ConfigureAwait(false);
            while (!await WaitForEndAsync(TimeSpan.FromSeconds(1), time.Token).ConfigureAwait(false));
            return true;
        }
        catch (Exception exception) when (exception is QmpException or SocketException or IOException or TimeoutException or InvalidDataException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            // The time is over, or QEMU closes the port at its end, just before the end of its process.
            return await WaitForEndAsync(timeout - TimeProvider.System.GetElapsedTime(start), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Waits until the process has ended.</summary>
    /// <returns>Whether it has ended in this time.</returns>
    internal async Task<bool> WaitForEndAsync(TimeSpan time, CancellationToken cancellationToken)
    {
        for (long start = TimeProvider.System.GetTimestamp(); IsRunning; await Task.Delay(50, cancellationToken).ConfigureAwait(false))
        {
            if (TimeProvider.System.GetElapsedTime(start) > time) return false;
        }
        return true;
    }

    /// <summary>Connects with the control port of QEMU. It has one user at a time.</summary>
    internal Task<QmpClient> ConnectQmpAsync(CancellationToken cancellationToken)
    {
        string qmp = Qmp ?? throw new IOException("QEMU was started without a control port.");
        return QmpClient.ConnectAsync(IPEndPoint.TryParse(qmp, out IPEndPoint? address) ? address : new UnixDomainSocketEndPoint(qmp), cancellationToken: cancellationToken);
    }

    /// <summary>Compares the values, also those of <see cref="Arguments"/>.</summary>
    /// <param name="other">Another virtual machine.</param>
    /// <returns>Whether all are equal.</returns>
    public bool Equals(VirtualMachine? other) => other is not null &&
        (ProcessId, Started, Qmp, Folder, Console, Program) == (other.ProcessId, other.Started, other.Qmp, other.Folder, other.Console, other.Program) && Arguments.AsSpan().SequenceEqual(other.Arguments);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(ProcessId, Started, Folder);

    /// <summary>Describes a process that was just started.</summary>
    /// <param name="process">The process of QEMU.</param>
    /// <param name="folder">Its folder.</param>
    /// <returns>The virtual machine.</returns>
    public static VirtualMachine Create(Process process, string folder)
    {
        ArgumentNullException.ThrowIfNull(process);
        return new VirtualMachine { ProcessId = process.Id, Started = process.StartTime.ToUniversalTime(), Folder = Path.GetFullPath(folder) };
    }
}

/// <summary>The machines that this PC knows: one file for each in the folder <c>devices</c>.</summary>
/// <param name="folder">The folder of the user, or <see langword="null"/> for <see cref="MelodyHome.Folder"/>.</param>
public sealed class DeviceStore(string? folder = null)
{
    private readonly string _folder = Path.Combine(folder ?? MelodyHome.Folder, "devices");

    /// <summary>Gives all machines, by their name. A file that cannot be read is left out.</summary>
    /// <returns>The machines.</returns>
    public IReadOnlyList<KnownDevice> List() =>
        !Directory.Exists(_folder) ? [] : [.. Directory.EnumerateFiles(_folder, "*.json").Select(static path => Read(path)).OfType<KnownDevice>().OrderBy(static device => device.Name, StringComparer.Ordinal)];

    /// <summary>Finds a machine.</summary>
    /// <param name="name">Its name.</param>
    /// <returns>The machine, or <see langword="null"/>.</returns>
    public KnownDevice? Find(string name) => PairingFile.IsValidName(name) ? Read(GetPath(name)) : null;

    /// <summary>Finds the machine that somebody means.</summary>
    /// <param name="name">Its name, or <see langword="null"/> when there is only one that can be meant: the one that runs.</param>
    /// <returns>The machine.</returns>
    /// <exception cref="MelodyDeviceException">There is none, or more than one.</exception>
    public KnownDevice Choose(string? name)
    {
        IReadOnlyList<KnownDevice> all = List();
        if (name is not null)
        {
            return all.FirstOrDefault(device => device.Name == name) ?? throw new MelodyDeviceException(
                $"This PC does not know the machine '{name}'. {(all.Count == 0 ? "It knows none." : $"It knows: {string.Join(", ", all.Select(static device => device.Name))}.")}", "'melody devices' lists the machines. 'melody vm start' starts a virtual one.");
        }

        KnownDevice[] possible = [.. all.Where(static device => device.IsPossible)];
        return possible.Length switch
        {
            1 => possible[0],
            0 => throw new MelodyDeviceException("No machine runs.", "Start a virtual one with 'melody vm start'."),
            _ => throw new MelodyDeviceException($"There is more than one machine: {string.Join(", ", possible.Select(static device => device.Name))}.", $"Name the one that you mean, for example with '--device {possible[0].Name}'."),
        };
    }

    /// <summary>Adds a machine, or replaces the one with its name.</summary>
    /// <param name="device">The machine.</param>
    /// <exception cref="ArgumentException">Its name or its key is not possible.</exception>
    /// <exception cref="MelodyDeviceException">Another program does not finish with the machines.</exception>
    public void Save(KnownDevice device)
    {
        using IDisposable @lock = Lock();
        SaveLocked(device);
    }

    /// <summary>Keeps the other programs from changing a machine.</summary>
    /// <returns>What ends it. Until then <see cref="SaveLocked"/> saves, and the other members that change something would wait for it in vain.</returns>
    /// <exception cref="MelodyDeviceException">Another program does not finish with the machines.</exception>
    internal IDisposable Lock() => MelodyHome.Lock(_folder);

    /// <summary>As <see cref="Save"/>, for the one who has <see cref="Lock"/>.</summary>
    internal void SaveLocked(KnownDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!PairingFile.IsValidName(device.Name)) throw new ArgumentException($"'{device.Name}' is not the name of a machine.", nameof(device));
        if (!PublicKeyHash.IsValid(device.MachineKey)) throw new ArgumentException("The key of the machine is not a SHA-256.", nameof(device));
        MelodyHome.WritePrivateFile(GetPath(device.Name), JsonSerializer.SerializeToUtf8Bytes(device, DeviceStoreJson.Default.KnownDevice));
    }

    /// <summary>Adds a machine that lets this PC in, because another PC has added this one.</summary>
    /// <param name="name">The name of the machine.</param>
    /// <param name="machineKey">Its <see cref="KnownDevice.MachineKey"/>.</param>
    /// <param name="address">Its address or the name of its host, with or without a port, or <see langword="null"/> for the name that it has in its network.</param>
    /// <param name="replaces">Whether it can take the place of another machine with this name.</param>
    /// <returns>The machine.</returns>
    /// <exception cref="ArgumentException">A value is not possible.</exception>
    /// <exception cref="MelodyDeviceException">This PC knows another machine with this name.</exception>
    public KnownDevice Join(string name, string machineKey, string? address, bool replaces)
    {
        if (!PairingFile.IsValidName(name)) throw new ArgumentException($"'{name}' is not the name of a machine.", nameof(name));
        if (!PublicKeyHash.IsValid(machineKey)) throw new ArgumentException("The key of the machine is not a SHA-256 of 64 hexadecimal digits in lower case.", nameof(machineKey));
        (string host, int port) = address is null ? (PairingFile.GetHostName(machineKey), KnownDevice.DefaultPort) : ParseAddress(address);
        using IDisposable @lock = Lock();
        KnownDevice? known = Find(name);
        KnownDevice device = known?.MachineKey == machineKey ? known with { Address = host, Port = port } : new KnownDevice { Name = name, Address = host, Port = port, MachineKey = machineKey };
        if (!replaces && known is not null && known.MachineKey != machineKey)
            throw new MelodyDeviceException($"This PC knows another machine '{name}' already.", "Give this one another name with '--name', only on this PC. Or add '--replace' to forget the other one.");
        SaveLocked(device);
        return device;
    }

    /// <summary>
    /// Remembers where a machine was reached, so that the next program finds it at once. An address with a name, such as <c>lab-pc.example</c>, stays: a person has chosen it, and it can be right again.
    /// </summary>
    /// <param name="device">The machine, with its new address.</param>
    internal void Move(KnownDevice device)
    {
        try
        {
            using IDisposable @lock = Lock();
            if (Find(device.Name) is not { Vm: null } known || known.MachineKey != device.MachineKey) return;
            if (IPAddress.TryParse(known.Address, out _) || known.Address == PairingFile.GetHostName(known.MachineKey)) SaveLocked(known with { Address = device.Address, Port = device.Port });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or MelodyDeviceException)
        {
            // The next program looks for the machine again.
        }
    }

    /// <summary>Forgets a machine.</summary>
    /// <param name="name">Its name.</param>
    /// <returns>Whether it was known.</returns>
    /// <exception cref="MelodyDeviceException">Another program does not finish with the machines.</exception>
    public bool Remove(string name)
    {
        if (Find(name) is null) return false;
        using IDisposable @lock = Lock();
        if (Find(name) is null) return false;
        File.Delete(GetPath(name));
        return true;
    }

    private static KnownDevice? Read(string path)
    {
        try
        {
            KnownDevice? device = JsonSerializer.Deserialize(MelodyHome.ReadFile(path), DeviceStoreJson.Default.KnownDevice);
            if (device is { BeforeStart: { } before, Vm.IsRunning: false }) device = before with { BeforeStart = null };
            return device is not null && device.Name == Path.GetFileNameWithoutExtension(path) && PublicKeyHash.IsValid(device.MachineKey) ? device : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static (string Host, int Port) ParseAddress(string address)
    {
        // It also reads "::1" and "[::1]:7700".
        if (IPEndPoint.TryParse(address, out IPEndPoint? endPoint)) return (endPoint.Address.ToString(), endPoint.Port == 0 ? KnownDevice.DefaultPort : endPoint.Port);
        string[] parts = address.Split(':');
        int port = KnownDevice.DefaultPort;
        bool isPossible = Uri.CheckHostName(parts[0]) == UriHostNameType.Dns && (parts.Length == 1 || (parts.Length == 2 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is > 0 and <= IPEndPoint.MaxPort));
        return isPossible ? (parts[0], port) : throw new ArgumentException($"'{address}' is not an address, such as 192.168.1.50 or lab-pc.example:7700.", nameof(address));
    }

    private string GetPath(string name) => Path.Combine(_folder, $"{name}.json");
}

/// <summary>The types of a file in <c>devices</c>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(KnownDevice))]
internal sealed partial class DeviceStoreJson : JsonSerializerContext;
