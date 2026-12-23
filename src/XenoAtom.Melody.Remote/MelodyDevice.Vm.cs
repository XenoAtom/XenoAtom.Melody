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

/// <summary>A picture of the screen.</summary>
/// <param name="Width">Its width in pixels.</param>
/// <param name="Height">Its height in pixels.</param>
/// <param name="Png">The picture as a PNG file.</param>
public sealed record ScreenCapture(int Width, int Height, byte[] Png);

/// <summary>What happens to keys.</summary>
public enum KeyAction
{
    /// <summary>All are pressed in their order, and released.</summary>
    Tap,

    /// <summary>All are pressed.</summary>
    Down,

    /// <summary>All are released.</summary>
    Up,
}

/// <summary>What the pointer does.</summary>
public enum PointerAction
{
    /// <summary>It moves.</summary>
    Move,

    /// <summary>It moves, and clicks once.</summary>
    Click,

    /// <summary>It moves, and clicks twice.</summary>
    DoubleClick,

    /// <summary>It moves, and presses the button.</summary>
    Down,

    /// <summary>It moves, and releases the button.</summary>
    Up,

    /// <summary>It moves, presses the button, moves to <see cref="PointerInput.ToX"/> and <see cref="PointerInput.ToY"/>, and releases it.</summary>
    Drag,

    /// <summary>It moves, and turns the wheel by <see cref="PointerInput.Steps"/>.</summary>
    Scroll,
}

/// <summary>A button of the pointer.</summary>
public enum PointerButton
{
    /// <summary>The left one.</summary>
    Left,

    /// <summary>The right one.</summary>
    Right,

    /// <summary>The middle one.</summary>
    Middle,
}

/// <summary>An action of the pointer. Its places are pixels of the last <see cref="ScreenCapture"/>.</summary>
/// <param name="Action">What it does.</param>
/// <param name="X">The distance from the left.</param>
/// <param name="Y">The distance from the top.</param>
public sealed record PointerInput(PointerAction Action, int X, int Y)
{
    /// <summary>Gets the button.</summary>
    public PointerButton Button { get; init; }

    /// <summary>Gets where <see cref="PointerAction.Drag"/> ends, from the left.</summary>
    public int ToX { get; init; }

    /// <summary>Gets where <see cref="PointerAction.Drag"/> ends, from the top.</summary>
    public int ToY { get; init; }

    /// <summary>Gets how far <see cref="PointerAction.Scroll"/> turns the wheel: down with a positive number, up with a negative one, 50 at most.</summary>
    public int Steps { get; init; }
}

/// <summary>A part of what a virtual machine has written to its console.</summary>
/// <param name="Text">The text, with the control characters that the machine has written.</param>
/// <param name="Cursor">Where the next part begins.</param>
/// <param name="HasMore">Whether there is more already.</param>
public sealed record ConsoleText(string Text, long Cursor, bool HasMore);

// What only a virtual machine can do. It goes through QEMU, so it works also when Melody does not answer.
public sealed partial class MelodyDevice
{
    private const int MaxTypedLength = 4096, MaxInputBatch = 64, MaxScrollSteps = 50, MaxConsoleRead = 64 * 1024;

    private static readonly TimeSpan s_maxShutdown = TimeSpan.FromSeconds(20), s_maxQuit = TimeSpan.FromSeconds(5), s_timeToFail = TimeSpan.FromMilliseconds(500);

    /// <summary>The size of the last picture, in which the caller has found the places.</summary>
    private volatile ScreenSize? _screenSize;

    /// <summary>Starts a virtual machine of this PC again, with the disk that it had. It goes on when this program ends. When several programs do this at the same moment, it starts once.</summary>
    /// <param name="store">The machines.</param>
    /// <param name="name">Its name, or <see langword="null"/> when there is only one.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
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
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            store.SaveLocked(started);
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

    /// <summary>Switches a virtual machine off. It stops its services first when it answers.</summary>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends when QEMU has ended.</returns>
    /// <exception cref="MelodyDeviceException">It is not a virtual machine of this PC, or somebody else has claimed it.</exception>
    public async Task StopVmAsync(CancellationToken cancellationToken = default)
    {
        VirtualMachine vm = GetVm();
        if (!vm.IsRunning) return;
        if (await TryClaimAsync(cancellationToken).ConfigureAwait(false))
        {
            bool isStopping = true;
            try
            {
                await Open<IServices>().PowerOffAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (JsonRpcException exception)
            {
                isStopping = exception.MayHaveRun; // The service that answers ends too, and the connection with it. To end QEMU now would be a power cut.
            }
            if (isStopping && await WaitForEndAsync(vm, s_maxShutdown, cancellationToken).ConfigureAwait(false)) return;
        }
        await ControlAsync(static (qmp, token) => qmp.QuitAsync(token), cancellationToken).ConfigureAwait(false);
        if (!await WaitForEndAsync(vm, s_maxQuit, cancellationToken).ConfigureAwait(false)) throw new MelodyDeviceException("QEMU does not end.", $"End its process {vm.ProcessId}.");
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
        await ControlAsync(static (qmp, token) => qmp.SystemResetAsync(token), cancellationToken).ConfigureAwait(false);
        return await WaitForStartAsync(before, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Takes a picture of the screen of a virtual machine.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The picture.</returns>
    /// <exception cref="MelodyDeviceException">It is not a virtual machine that runs on this PC, or it has no screen.</exception>
    public Task<ScreenCapture> CaptureScreenAsync(CancellationToken cancellationToken = default) => ControlAsync(CaptureAsync, cancellationToken);

    /// <summary>Uses the keyboard of a virtual machine.</summary>
    /// <param name="keys">The names of the keys as QEMU has them, such as <c>ctrl</c>, <c>a</c> or <c>f4</c>, or a usual one such as <c>enter</c>.</param>
    /// <param name="action">What happens to them.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the machine has got them.</returns>
    /// <exception cref="MelodyDeviceException">There is no such key, it is not a virtual machine that runs on this PC, or somebody else has claimed it.</exception>
    public async Task SendKeysAsync(IReadOnlyList<string> keys, KeyAction action = KeyAction.Tap, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        QmpInputEvent[] events;
        try
        {
            events = action == KeyAction.Tap ? QmpKeyMapper.CreateKeyCombo(keys) : [.. keys.Select(key => QmpKeyEvent.FromQCode(QmpKeyMapper.NormalizeKeyName(key), action == KeyAction.Down))];
        }
        catch (ArgumentException exception)
        {
            throw new MelodyDeviceException(exception.Message, "Use the names of QEMU, such as ctrl, alt, shift, ret, esc, tab, spc, up, f1 or a.", exception);
        }
        await UseInputAsync((qmp, token) => qmp.SendInputEventsAsync(events, cancellationToken: token), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Types a text on the keyboard of a virtual machine, with the keys of a US keyboard.</summary>
    /// <param name="text">The text: ASCII, 4096 characters at most.</param>
    /// <param name="cancellationToken">Stops to type.</param>
    /// <returns>A task that ends when the machine has got it.</returns>
    /// <exception cref="MelodyDeviceException">It has a character that this keyboard does not have, it is not a virtual machine that runs on this PC, or somebody else has claimed it.</exception>
    public async Task TypeAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        QmpInputEvent[] events;
        try
        {
            events = text.Length <= MaxTypedLength ? QmpKeyMapper.FromAsciiText(text) : throw new ArgumentException($"The text has {text.Length} characters.");
        }
        catch (ArgumentException exception)
        {
            throw new MelodyDeviceException(exception.Message, $"Type only ASCII, at most {MaxTypedLength} characters at a time.", exception);
        }

        await UseInputAsync(async (qmp, token) =>
        {
            for (int offset = 0; offset < events.Length;)
            {
                // Each batch ends with all keys released, so nothing stays pressed when it is the last one.
                int count = 0, pressed = 0;
                for (int i = 0; i < MaxInputBatch && offset + i < events.Length; i++)
                {
                    pressed += ((QmpKeyEvent)events[offset + i]).Down ? 1 : -1;
                    if (pressed == 0) count = i + 1;
                }
                await qmp.SendInputEventsAsync(events.AsMemory(offset, count), cancellationToken: token).ConfigureAwait(false);
                offset += count;
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Uses the pointer of a virtual machine.</summary>
    /// <param name="input">What it does.</param>
    /// <param name="cancellationToken">Cancels the call. No button stays pressed after it.</param>
    /// <returns>A task that ends when the machine has got it.</returns>
    /// <exception cref="MelodyDeviceException">A place is outside of the screen, it is not a virtual machine that runs on this PC, or somebody else has claimed it.</exception>
    public Task SendPointerAsync(PointerInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Action == PointerAction.Scroll && (input.Steps == 0 || Math.Abs((long)input.Steps) > MaxScrollSteps))
        {
            throw new MelodyDeviceException($"{input.Steps} is not a number of steps for the wheel.", $"Use 1 to {MaxScrollSteps} for down, -1 to -{MaxScrollSteps} for up.");
        }
        return UseInputAsync((qmp, token) => SendPointerAsync(qmp, input, token), cancellationToken);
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

    private static async Task<bool> WaitForEndAsync(VirtualMachine vm, TimeSpan time, CancellationToken cancellationToken)
    {
        for (long start = TimeProvider.System.GetTimestamp(); vm.IsRunning; await Task.Delay(50, cancellationToken).ConfigureAwait(false))
        {
            if (TimeProvider.System.GetElapsedTime(start) > time) return false;
        }
        return true;
    }

    private async Task SendPointerAsync(QmpClient qmp, PointerInput input, CancellationToken cancellationToken)
    {
        if (_screenSize is null) await CaptureAsync(qmp, cancellationToken).ConfigureAwait(false);
        QmpInputButton button = input.Action == PointerAction.Scroll ? (input.Steps < 0 ? QmpInputButton.WheelUp : QmpInputButton.WheelDown) :
            input.Button switch { PointerButton.Right => QmpInputButton.Right, PointerButton.Middle => QmpInputButton.Middle, _ => QmpInputButton.Left };
        QmpInputEvent[]? end = input.Action == PointerAction.Drag ? GetPlace(input.ToX, input.ToY) : null;

        await qmp.SendInputEventsAsync(GetPlace(input.X, input.Y), cancellationToken: cancellationToken).ConfigureAwait(false);
        switch (input.Action)
        {
            case PointerAction.Down or PointerAction.Up:
                await PressAsync(input.Action == PointerAction.Down, cancellationToken).ConfigureAwait(false);
                break;
            case not PointerAction.Move:
                int count = input.Action switch { PointerAction.DoubleClick => 2, PointerAction.Scroll => Math.Abs(input.Steps), _ => 1 };
                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        await PressAsync(true, cancellationToken).ConfigureAwait(false);
                        if (end is not null) await qmp.SendInputEventsAsync(end, cancellationToken: cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        using var time = new CancellationTokenSource(s_maxQuit); // Not the one of the caller: the button must not stay pressed.
                        await PressAsync(false, time.Token).ConfigureAwait(false);
                    }
                }
                break;
        }

        Task PressAsync(bool down, CancellationToken token) => qmp.SendInputEventsAsync(new QmpInputEvent[] { new QmpButtonEvent(button, down) }, cancellationToken: token);
    }

    private QmpInputEvent[] GetPlace(int x, int y)
    {
        (int width, int height) = _screenSize!;
        if (x < 0 || y < 0 || x >= width || y >= height) throw new MelodyDeviceException($"{x},{y} is outside of the screen, which has {width} x {height} pixels.", "Take a picture of the screen, and use the pixels of this picture.");
        (QmpAbsEvent absoluteX, QmpAbsEvent absoluteY) = QmpAbsEvent.FromPixelCoordinates(x, y, width, height);
        return [absoluteX, absoluteY];
    }

    private async Task<ScreenCapture> CaptureAsync(QmpClient qmp, CancellationToken cancellationToken)
    {
        // QEMU writes the picture to a file. Only this user can read this folder.
        string folder = Directory.CreateTempSubdirectory("melody-screen-").FullName, path = Path.Combine(folder, "screen");
        try
        {
            byte[] png;
            try
            {
                await qmp.ScreendumpAsync(path, QmpImageFormat.Png, cancellationToken: cancellationToken).ConfigureAwait(false);
                png = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (QmpCommandException)
            {
                // This QEMU was built without PNG.
                await qmp.ScreendumpAsync(path, cancellationToken: cancellationToken).ConfigureAwait(false);
                png = PpmToPngConverter.Convert(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false));
            }
            if (!PpmToPngConverter.TryReadPngDimensions(png, out int width, out int height)) throw new InvalidDataException("QEMU has written no picture.");
            _screenSize = new ScreenSize(width, height);
            return new ScreenCapture(width, height, png);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private async Task UseInputAsync(Func<QmpClient, CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        GetVm();
        await TryClaimAsync(cancellationToken).ConfigureAwait(false);
        await ControlAsync(action, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Claims the machine if it answers. One that does not answer can still be controlled through QEMU.</summary>
    /// <returns>Whether it answers.</returns>
    private async Task<bool> TryClaimAsync(CancellationToken cancellationToken)
    {
        await using var device = new MelodyDevice(Device, _key, _options with { Deadline = TimeSpan.FromSeconds(1) });
        try
        {
            await device.ClaimAsync(cancellationToken).ConfigureAwait(false);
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
            EndPoint endPoint = IPEndPoint.TryParse(vm.Qmp, out IPEndPoint? address) ? address : new UnixDomainSocketEndPoint(vm.Qmp);
            await using QmpClient qmp = await QmpClient.ConnectAsync(endPoint, cancellationToken: cancellationToken).ConfigureAwait(false);
            return await action(qmp, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is QmpException or SocketException or IOException or TimeoutException or InvalidDataException)
        {
            throw new MelodyDeviceException($"QEMU does not do it for {Name}: {exception.Message}", $"Another program can use its control port {vm.Qmp}, which has one user at a time. 'melody vm console --device {Name}' shows what the machine writes.", exception);
        }
    }

    private VirtualMachine GetVm() => Device.Vm ?? throw new MelodyDeviceException($"{Name} is not a virtual machine of this PC.", "'melody devices' lists the machines and what they are.");

    private sealed record ScreenSize(int Width, int Height);
}
