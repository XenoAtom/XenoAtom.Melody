// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Qmp;

namespace XenoAtom.Melody.Remote;

/// <summary>A part of what a virtual machine has written to its console.</summary>
/// <param name="Text">The text, with the control characters that the machine has written.</param>
/// <param name="Cursor">Where the next part begins.</param>
/// <param name="HasMore">Whether there is more already.</param>
public sealed record ConsoleText(string Text, long Cursor, bool HasMore);

// What only a virtual machine of this PC can do. It goes through QEMU, so it works also when Melody does not answer.
public sealed partial class MelodyDevice
{
    private const int MaxConsoleRead = 64 * 1024;

    private static readonly TimeSpan s_maxQuit = TimeSpan.FromSeconds(5), s_timeToFail = TimeSpan.FromMilliseconds(500);

    /// <summary>Gets how long a virtual machine has to switch itself off. A service has 15 seconds for its end.</summary>
    internal TimeSpan MaxShutdown { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Starts a virtual machine of this PC again, with the disk that it had. It goes on when this program ends. When several programs do this at the same moment, it starts once.</summary>
    /// <param name="store">The machines.</param>
    /// <param name="name">Its name, or <see langword="null"/> when there is only one.</param>
    /// <param name="cancellationToken">Stops waiting. A process that has already started remains registered and keeps running.</param>
    /// <returns>The machine. It does not answer yet. One that runs already is returned as it is.</returns>
    /// <exception cref="MelodyDeviceException">There is no such machine, or QEMU does not start.</exception>
    public static async Task<KnownDevice> StartVmAsync(DeviceStore store, string? name = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        const string Build = "Build and start one with 'dotnet run --project XenoAtom.Melody.Builder -- dev' in the folder src of Melody.";
        KnownDevice[] machines = [.. store.List().Where(static device => device.Vm is not null)];
        KnownDevice device = name is not null ? store.Choose(name) : machines.Length switch
        {
            1 => machines[0],
            0 => throw new MelodyDeviceException("This PC knows no virtual machine.", Build),
            _ => throw new MelodyDeviceException($"There is more than one virtual machine: {string.Join(", ", machines.Select(static device => device.Name))}.", $"Name the one that you mean, for example with '--device {machines[0].Name}'."),
        };

        // Until QEMU runs and is known. Another program could have started it meanwhile.
        using IDisposable @lock = await Task.Run(store.Lock, cancellationToken).ConfigureAwait(false);
        device = store.Choose(device.Name);
        if (device.Vm is not { } vm) throw new MelodyDeviceException($"{device.Name} is not a virtual machine.", "Switch it on by hand.");
        if (vm.IsRunning) return device;
        if (vm.Program is null || !File.Exists(vm.Program) || !Directory.Exists(vm.Folder)) throw new MelodyDeviceException($"{device.Name} cannot be started again: its program or its folder {vm.Folder} does not exist.", Build);
        cancellationToken.ThrowIfCancellationRequested();

        string log = Path.Combine(vm.Folder, "qemu.log");
        using Process process = StartDetached(vm, log);
        KnownDevice started = device with { Vm = vm with { ProcessId = process.Id, Started = process.StartTime.ToUniversalTime() } };
        // A wrong option or a port that another program uses ends it at once.
        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        time.CancelAfter(s_timeToFail);
        try
        {
            await process.WaitForExitAsync(time.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            store.SaveLocked(started);
            cancellationToken.ThrowIfCancellationRequested();
            return started;
        }
        string reason = string.Join(' ', (await File.ReadAllLinesAsync(log, cancellationToken).ConfigureAwait(false)).Select(static line => line.Trim()).Where(static line => line.Length > 0).TakeLast(3));
        throw new MelodyDeviceException($"QEMU has ended with the code {process.ExitCode}: {(reason.Length == 0 ? "it says nothing" : reason)}", $"Its messages are in {log}. When another program uses a port, end that program, or use other ports: {Build}");
    }

    private static Process StartDetached(VirtualMachine vm, string log)
    {
        try
        {
            using SafeFileHandle output = File.OpenHandle(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return Process.Start(new ProcessStartInfo(vm.Program!, vm.Arguments) { WorkingDirectory = vm.Folder, StartDetached = true, StandardOutputHandle = output, StandardErrorHandle = output })!;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            throw new MelodyDeviceException($"QEMU does not start: {exception.Message}", $"Check {vm.Program} and the folder {vm.Folder}.", exception);
        }
    }

    /// <summary>Switches a virtual machine off. It stops its services first, also when it still starts. Only one that does not end within 20 seconds loses its power.</summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends when QEMU has ended.</returns>
    /// <exception cref="MelodyDeviceException">It is not a virtual machine of this PC, or somebody else has claimed it.</exception>
    public async Task StopVmAsync(CancellationToken cancellationToken = default)
    {
        VirtualMachine vm = GetVm();
        if (!vm.IsRunning) return;
        bool isStopping = await TryClaimAsync(cancellationToken).ConfigureAwait(false);
        if (isStopping)
        {
            try
            {
                await Open<IServices>().PowerOffAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (JsonRpcException exception)
            {
                isStopping = exception.MayHaveRun; // The service that answers ends too, and the connection with it.
            }
        }
        if (await (isStopping ? vm.WaitForEndAsync(MaxShutdown, cancellationToken) : vm.SwitchOffAsync(MaxShutdown, cancellationToken)).ConfigureAwait(false)) return;
        await ControlAsync(static (qmp, token) => qmp.QuitAsync(token), cancellationToken).ConfigureAwait(false);
        if (!await vm.WaitForEndAsync(s_maxQuit, cancellationToken).ConfigureAwait(false)) throw new MelodyDeviceException("QEMU does not end.", $"End its process {vm.ProcessId}.");
    }

    /// <summary>Starts a virtual machine again at once, as its reset button does, and waits until it answers. What was not written to the disk is lost.</summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>How it has started.</returns>
    /// <exception cref="JsonRpcException">The machine does not come back.</exception>
    /// <exception cref="MelodyDeviceException">It is not a virtual machine that runs on this PC, or somebody else has claimed it.</exception>
    public async Task<MachineStart> ResetVmAsync(CancellationToken cancellationToken = default)
    {
        GetVm();
        LogPosition? before = await TryClaimAsync(cancellationToken).ConfigureAwait(false) ? await GetLogPositionAsync(cancellationToken).ConfigureAwait(false) : null;
        await _holding.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ControlAsync(async (qmp, token) =>
            {
                try
                {
                    await qmp.SystemResetAsync(token).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not QmpCommandException)
                {
                    // Without an answer, QEMU can have done it too.
                    ForgetBeforeReset();
                    throw;
                }
                ForgetBeforeReset();
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _holding.Release();
        }
        return await WaitForStartAsync(before, cancellationToken).ConfigureAwait(false);

        void ForgetBeforeReset()
        {
            _held.Clear();
            RenewConnections();
        }
    }

    /// <summary>Reads what a virtual machine has written to its console, also after it has ended.</summary>
    /// <param name="cursor">Where to begin: 0, or the <see cref="ConsoleText.Cursor"/> of the last part. A negative number counts from the end.</param>
    /// <param name="maxLength">How many bytes at most, up to 65536.</param>
    /// <returns>The text.</returns>
    /// <exception cref="MelodyDeviceException">It is not a virtual machine of this PC, or it has no console.</exception>
    public ConsoleText ReadConsole(long cursor, int maxLength = 16 * 1024)
    {
        string path = GetVm().Console ?? throw new MelodyDeviceException($"{Name} writes no console.", $"'melody logs --device {Name}' has its messages.");
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long length = file.Length;
            // A new start of the machine begins a new file.
            long start = cursor < 0 ? Math.Max(0, length + cursor) : cursor > length ? 0 : cursor;
            byte[] bytes = new byte[Math.Min(length - start, Math.Clamp(maxLength, 4, MaxConsoleRead))];
            file.Position = start;
            int count = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            // The next part begins with the rest of a character that is not complete.
            int skipped = 0;
            while (cursor < 0 && skipped < Math.Min(count, 3) && (bytes[skipped] & 0xC0) == 0x80) skipped++;
            int end = GetEndOfText(bytes.AsSpan(0, count));
            return new ConsoleText(Encoding.UTF8.GetString(bytes, skipped, Math.Max(0, end - skipped)), start + end, start + end < length && end > 0);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new MelodyDeviceException($"The console of {Name} cannot be read: {exception.Message}", $"Start it again with 'melody vm start --device {Name}'.", exception);
        }
    }

    private static int GetEndOfText(ReadOnlySpan<byte> bytes)
    {
        for (int i = 1; i <= Math.Min(3, bytes.Length); i++)
        {
            byte value = bytes[^i];
            if ((value & 0xC0) == 0x80) continue;
            int needed = value >= 0xF0 ? 4 : value >= 0xE0 ? 3 : value >= 0xC0 ? 2 : 1;
            return needed > i ? bytes.Length - i : bytes.Length;
        }
        return bytes.Length;
    }

    /// <summary>Claims the machine if it answers. One that does not answer can still be controlled through QEMU.</summary>
    /// <returns>Whether it answers.</returns>
    private Task<bool> TryClaimAsync(CancellationToken cancellationToken) => TryAskAsync(device => device.ClaimAsync(cancellationToken));

    /// <summary>Looks whether the machine answers.</summary>
    private Task<bool> AnswersAsync(CancellationToken cancellationToken) => TryAskAsync(device => device.Open<IDevlink>().GetDeviceAsync(cancellationToken));

    /// <summary>Asks the machine something that it answers at once when it answers at all.</summary>
    private async Task<bool> TryAskAsync(Func<MelodyDevice, Task> ask)
    {
        await using var device = new MelodyDevice(Device, _key, _options with { Deadline = TimeSpan.FromSeconds(1) });
        try
        {
            await ask(device).ConfigureAwait(false);
            return true;
        }
        catch (JsonRpcException)
        {
            return false;
        }
    }

    private Task ControlAsync(Func<QmpClient, CancellationToken, Task> action, CancellationToken cancellationToken) => ControlAsync(async (qmp, token) =>
    {
        await action(qmp, token).ConfigureAwait(false);
        return true;
    }, cancellationToken);

    /// <summary>Uses the control port of QEMU. It has one user at a time, so each action connects and leaves.</summary>
    private async Task<T> ControlAsync<T>(Func<QmpClient, CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        VirtualMachine vm = GetVm();
        if (!vm.IsRunning) throw new MelodyDeviceException($"{Name} does not run.", $"Start it with 'melody vm start --device {Name}'.");
        if (vm.Qmp is null) throw new MelodyDeviceException($"{Name} was started without the control port of QEMU.", "Start it with 'melody vm start'.");
        try
        {
            await using QmpClient qmp = await vm.ConnectQmpAsync(cancellationToken).ConfigureAwait(false);
            return await action(qmp, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is QmpException or SocketException or IOException or TimeoutException or InvalidDataException)
        {
            throw new MelodyDeviceException($"QEMU does not do it for {Name}: {exception.Message}", $"Another program can use its control port {vm.Qmp}, which has one user at a time. 'melody vm console --device {Name}' shows what the machine writes.", exception);
        }
    }

    private VirtualMachine GetVm() => Device.Vm ?? throw new MelodyDeviceException($"{Name} is not a virtual machine of this PC.", "'melody devices' lists the machines and what they are.");
}
