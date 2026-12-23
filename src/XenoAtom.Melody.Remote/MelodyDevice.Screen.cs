// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Qmp;

namespace XenoAtom.Melody.Remote;

/// <summary>A picture of the screen.</summary>
/// <param name="Width">Its width in pixels.</param>
/// <param name="Height">Its height in pixels.</param>
/// <param name="Png">The picture as a PNG file.</param>
public sealed record ScreenCapture(int Width, int Height, byte[] Png)
{
    /// <summary>Gets whether the screen did not change for the time that the caller has asked for, or <see langword="null"/> when nobody has looked.</summary>
    public bool? IsQuiet { get; init; }

    /// <summary>Gets why QEMU has taken the picture and not Melody, or <see langword="null"/>.</summary>
    public string? WhyQemu { get; init; }
}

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

/// <summary>An action of the pointer. Its places are pixels of the last <see cref="ScreenCapture"/> of the screen.</summary>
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

// The screen, the keyboard and the pointer. Melody does it on every machine. Only when it does not answer, for example during a boot or after a kernel panic, QEMU does it for a virtual machine.
public sealed partial class MelodyDevice
{
    private const int MaxTypedLength = 4096, MaxInputBatch = 64, MaxScrollSteps = 50;

    /// <summary>The longest time for which a picture can wait until the screen does not change. The machine then takes it anyway.</summary>
    private static readonly TimeSpan s_maxQuiet = TimeSpan.FromSeconds(10);

    /// <summary>The time to release a button, which must not stay down when the caller has cancelled.</summary>
    private static readonly TimeSpan s_maxRelease = TimeSpan.FromSeconds(5);

    /// <summary>The size of the last picture of the screen, in which the caller has found the places.</summary>
    private volatile ScreenSize? _screenSize;

    /// <summary>The keys and buttons that are down, and whether QEMU or Melody has pressed them. Each of both has a keyboard and a pointer of its own.</summary>
    private readonly HashSet<(string Name, bool IsQemu)> _held = [];

    /// <summary>One call at a time presses or releases, so that <see cref="_held"/> has the same order as the keyboards.</summary>
    private readonly SemaphoreSlim _holding = new(1);

    /// <summary>Takes a picture of the screen, or of the surface of one app.</summary>
    /// <param name="surface">The <see cref="SurfaceInfo.Id"/> of a surface, also when it is behind another one, or <see langword="null"/> for the screen.</param>
    /// <param name="quiet">How long the screen must not have changed before, 10 seconds at most. When it does not come to rest in 10 seconds, the picture is taken anyway.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The picture. QEMU takes the one of a virtual machine that does not answer, and does not wait.</returns>
    /// <exception cref="MelodyDeviceException">The machine does not answer, or it has no screen or no such surface.</exception>
    public async Task<ScreenCapture> CaptureScreenAsync(int? surface = null, TimeSpan quiet = default, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(quiet, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(quiet, s_maxQuiet);
        MelodyDeviceException? failure = null;
        if (Device.Vm is null || await AnswersAsync(cancellationToken).ConfigureAwait(false))
        {
            try
            {
                ScreenCapture capture = await _link.GetPictureAsync(surface, quiet, _options.Deadline + s_maxQuiet, cancellationToken).ConfigureAwait(false);
                if (surface is null) _screenSize = new ScreenSize(capture.Width, capture.Height);
                return capture;
            }
            catch (MelodyDeviceException exception) when (Device.Vm is not null && surface is null)
            {
                failure = exception;
            }
        }
        else if (surface is not null)
        {
            throw new MelodyDeviceException($"{Name} does not answer, and QEMU does not know the surfaces.", $"Take a picture of the screen, or look at what the machine writes: 'melody vm console --device {Name}'.");
        }

        ScreenCapture picture = await ControlAsync(CaptureAsync, cancellationToken).ConfigureAwait(false);
        _screenSize = new ScreenSize(picture.Width, picture.Height);
        return picture with { WhyQemu = failure?.Message ?? GetWhyNoAnswer() };
    }

    /// <summary>Uses the keyboard.</summary>
    /// <param name="keys">Names of <see cref="KeyNames"/> in upper or lower case, such as <c>Ctrl</c>, <c>A</c> or <c>F4</c>. One text can have several with a plus between them.</param>
    /// <param name="action">What happens to them. Keys that stay down are released by the one that has pressed them, Melody or QEMU.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Why QEMU has done it and not Melody, or <see langword="null"/>.</returns>
    /// <exception cref="MelodyDeviceException">There is no such key, or somebody else has claimed the machine.</exception>
    /// <exception cref="JsonRpcException">The machine does not do it.</exception>
    public Task<string?> SendKeysAsync(IReadOnlyList<string> keys, KeyAction action = KeyAction.Tap, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        ScreenKey[] all = ScreenKey.Parse(keys);
        string[] names = [.. all.Select(static key => key.Name)];
        string text = string.Join('+', names);
        if (action == KeyAction.Tap)
        {
            QmpInputEvent[] combo = QmpKeyMapper.CreateKeyCombo([.. all.Select(static key => key.QemuName)]);
            return UseInputAsync((input, token) => input.PressKeysAsync(text, token), (qmp, token) => qmp.SendInputEventsAsync(combo, cancellationToken: token), cancellationToken);
        }

        bool isDown = action == KeyAction.Down;
        QmpInputEvent[] events = [.. all.Select(key => QmpKeyEvent.FromQCode(key.QemuName, isDown))];
        return HoldAsync(names, isDown, (input, token) => input.SetKeysAsync(text, isDown, token), (qmp, token) => qmp.SendInputEventsAsync(events, cancellationToken: token), cancellationToken);
    }

    /// <summary>Types a text, with the keys of a US keyboard.</summary>
    /// <param name="text">The text: ASCII, 4096 characters at most. The end of a line is the key <c>Enter</c>.</param>
    /// <param name="cancellationToken">Stops to type.</param>
    /// <returns>Why QEMU has done it and not Melody, or <see langword="null"/>.</returns>
    /// <exception cref="MelodyDeviceException">The text has a character without a key, or somebody else has claimed the machine.</exception>
    /// <exception cref="JsonRpcException">The machine does not do it.</exception>
    public Task<string?> TypeAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        text = text.ReplaceLineEndings("\n");
        QmpInputEvent[] events;
        try
        {
            events = text.Length <= MaxTypedLength ? QmpKeyMapper.FromAsciiText(text) : throw new ArgumentException($"The text has {text.Length} characters.");
        }
        catch (ArgumentException exception)
        {
            throw new MelodyDeviceException(exception.Message, $"Type only ASCII, at most {MaxTypedLength} characters at a time.", exception);
        }

        return UseInputAsync((input, token) => input.TypeTextAsync(text, token), async (qmp, token) =>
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
        }, cancellationToken);
    }

    /// <summary>Uses the pointer. When nobody has taken a picture of the screen before, it does that first, because the places are its pixels.</summary>
    /// <param name="input">What it does.</param>
    /// <param name="cancellationToken">Cancels the call. No button stays pressed after it, except with <see cref="PointerAction.Down"/>.</param>
    /// <returns>Why QEMU has done it and not Melody, or <see langword="null"/>.</returns>
    /// <exception cref="MelodyDeviceException">A place is outside of the screen, there is no screen, or somebody else has claimed the machine.</exception>
    /// <exception cref="JsonRpcException">The machine does not do it.</exception>
    public async Task<string?> SendPointerAsync(PointerInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (input.Action == PointerAction.Scroll && (input.Steps == 0 || Math.Abs((long)input.Steps) > MaxScrollSteps))
        {
            throw new MelodyDeviceException($"{input.Steps} is not a number of steps for the wheel.", $"Use 1 to {MaxScrollSteps} for down, -1 to -{MaxScrollSteps} for up.");
        }

        if (_screenSize is null) await CaptureScreenAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        ScreenSize size = _screenSize!;
        Check(input.X, input.Y);
        if (input.Action == PointerAction.Drag) Check(input.ToX, input.ToY);
        return await (input.Action is PointerAction.Down or PointerAction.Up
            ? HoldAsync([$"the button {input.Button}"], input.Action == PointerAction.Down, UseMelodyAsync, UseQemuAsync, cancellationToken)
            : UseInputAsync(UseMelodyAsync, UseQemuAsync, cancellationToken)).ConfigureAwait(false);

        Task UseMelodyAsync(IInput melody, CancellationToken token) => SendPointerAsync(melody, input, size, token);

        Task UseQemuAsync(QmpClient qmp, CancellationToken token) => SendPointerAsync(qmp, input, size, token);

        void Check(int x, int y)
        {
            if (x < 0 || y < 0 || x >= size.Width || y >= size.Height) throw new MelodyDeviceException($"{x},{y} is outside of the screen, which has {size.Width} x {size.Height} pixels.", "Take a picture of the screen, and use the pixels of this picture.");
        }
    }

    private static async Task SendPointerAsync(IInput input, PointerInput pointer, ScreenSize size, CancellationToken cancellationToken)
    {
        await MoveAsync(pointer.X, pointer.Y).ConfigureAwait(false);
        switch (pointer.Action)
        {
            case PointerAction.Down or PointerAction.Up:
                await input.SetButtonAsync(pointer.Button, pointer.Action == PointerAction.Down, cancellationToken).ConfigureAwait(false);
                break;
            case PointerAction.Click or PointerAction.DoubleClick:
                await input.ClickAsync(pointer.Button, cancellationToken).ConfigureAwait(false);
                if (pointer.Action == PointerAction.DoubleClick) await input.ClickAsync(pointer.Button, cancellationToken).ConfigureAwait(false);
                break;
            case PointerAction.Scroll:
                await input.ScrollAsync(0, pointer.Steps, cancellationToken).ConfigureAwait(false);
                break;
            case PointerAction.Drag:
                try
                {
                    await input.SetButtonAsync(pointer.Button, isDown: true, cancellationToken).ConfigureAwait(false);
                    await MoveAsync(pointer.ToX, pointer.ToY).ConfigureAwait(false);
                }
                finally
                {
                    using var time = new CancellationTokenSource(s_maxRelease);
                    await input.SetButtonAsync(pointer.Button, isDown: false, time.Token).ConfigureAwait(false);
                }
                break;
        }

        // The middle of the pixel, so that no rounding ends in the one beside it.
        Task MoveAsync(int x, int y) => input.MovePointerAsync((x + 0.5) / size.Width, (y + 0.5) / size.Height, cancellationToken);
    }

    private static async Task SendPointerAsync(QmpClient qmp, PointerInput input, ScreenSize size, CancellationToken cancellationToken)
    {
        QmpInputButton button = input.Action == PointerAction.Scroll ? (input.Steps < 0 ? QmpInputButton.WheelUp : QmpInputButton.WheelDown) :
            input.Button switch
            {
                PointerButton.Right => QmpInputButton.Right,
                PointerButton.Middle => QmpInputButton.Middle,
                PointerButton.Back => QmpInputButton.Side,
                PointerButton.Forward => QmpInputButton.Extra,
                _ => QmpInputButton.Left,
            };
        await MoveAsync(input.X, input.Y).ConfigureAwait(false);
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
                        if (input.Action == PointerAction.Drag) await MoveAsync(input.ToX, input.ToY).ConfigureAwait(false);
                    }
                    finally
                    {
                        using var time = new CancellationTokenSource(s_maxRelease);
                        await PressAsync(false, time.Token).ConfigureAwait(false);
                    }
                }
                break;
        }

        Task MoveAsync(int x, int y)
        {
            (QmpAbsEvent absoluteX, QmpAbsEvent absoluteY) = QmpAbsEvent.FromPixelCoordinates(x, y, size.Width, size.Height);
            return qmp.SendInputEventsAsync(new QmpInputEvent[] { absoluteX, absoluteY }, cancellationToken: cancellationToken);
        }

        Task PressAsync(bool down, CancellationToken token) => qmp.SendInputEventsAsync(new QmpInputEvent[] { new QmpButtonEvent(button, down) }, cancellationToken: token);
    }

    private static async Task<ScreenCapture> CaptureAsync(QmpClient qmp, CancellationToken cancellationToken)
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
            return new ScreenCapture(width, height, png);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>Lets Melody use its input, or QEMU when <c>melody.input</c> of a virtual machine does not answer. After its answer nobody else does it, so nothing is typed twice.</summary>
    private async Task<string?> UseInputAsync(Func<IInput, CancellationToken, Task> useMelody, Func<QmpClient, CancellationToken, Task> useQemu, CancellationToken cancellationToken)
    {
        IInput input = Open<IInput>();
        string? whyQemu = await ClaimInputAsync(input, cancellationToken).ConfigureAwait(false);
        if (whyQemu is null) await useMelody(input, cancellationToken).ConfigureAwait(false);
        else await ControlAsync(useQemu, cancellationToken).ConfigureAwait(false);
        return whyQemu;
    }

    /// <summary>Presses keys or a button that stay down, or releases them. The one that has pressed something also has to release it, even when the other one would be the first choice now.</summary>
    /// <param name="names">Their names.</param>
    /// <param name="isDown">Whether they are pressed or released.</param>
    /// <param name="useMelody">Does it with the input of Melody.</param>
    /// <param name="useQemu">Does it with the input of QEMU.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    private async Task<string?> HoldAsync(string[] names, bool isDown, Func<IInput, CancellationToken, Task> useMelody, Func<QmpClient, CancellationToken, Task> useQemu, CancellationToken cancellationToken)
    {
        await _holding.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            IInput input = Open<IInput>();
            string? whyQemu = await ClaimInputAsync(input, cancellationToken).ConfigureAwait(false);
            if (isDown)
            {
                if (whyQemu is null) await PressAsync(isQemu: false, () => useMelody(input, cancellationToken)).ConfigureAwait(false);
                else await ControlAsync((qmp, token) => PressAsync(isQemu: true, () => useQemu(qmp, token)), cancellationToken).ConfigureAwait(false);
                return whyQemu;
            }

            // Another program can have pressed what is not known here. The first choice releases it.
            string[] heldByMelody = [.. names.Where(name => _held.Contains((name, false)))], heldByQemu = [.. names.Where(name => _held.Contains((name, true)))];
            bool hasOther = names.Except(heldByMelody).Except(heldByQemu).Any();
            bool usesQemu = heldByQemu.Length > 0 || (hasOther && whyQemu is not null);
            if (usesQemu)
            {
                await ControlAsync(useQemu, cancellationToken).ConfigureAwait(false);
                Forget(heldByQemu, isQemu: true);
            }
            if (heldByMelody.Length > 0 || (hasOther && whyQemu is null))
            {
                if (whyQemu is not null)
                {
                    throw new MelodyDeviceException($"Melody has pressed {string.Join('+', heldByMelody)}, so QEMU cannot release it. {whyQemu}", "Release it again when the machine answers. A restart of the machine releases it too.");
                }
                await useMelody(input, cancellationToken).ConfigureAwait(false);
                Forget(heldByMelody, isQemu: false);
            }
            return usesQemu ? whyQemu ?? "QEMU has pressed it." : null;
        }
        finally
        {
            _holding.Release();
        }

        // Remembers it before the call, which can fail after it has pressed something. Only an answer that refuses the call tells that nothing is pressed.
        async Task PressAsync(bool isQemu, Func<Task> press)
        {
            string[] added = [.. names.Where(name => _held.Add((name, isQemu)))];
            try
            {
                await press().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is QmpCommandException or JsonRpcException { MayHaveRun: false })
            {
                Forget(added, isQemu);
                throw;
            }
        }

        void Forget(string[] released, bool isQemu)
        {
            foreach (string name in released) _held.Remove((name, isQemu));
        }
    }

    /// <summary>Claims the machine, and asks a virtual one whether its input answers.</summary>
    /// <returns>Why QEMU has to do it, or <see langword="null"/>.</returns>
    private async Task<string?> ClaimInputAsync(IInput input, CancellationToken cancellationToken)
    {
        if (Device.Vm is null)
        {
            await ClaimAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        if (!await TryClaimAsync(cancellationToken).ConfigureAwait(false)) return GetWhyNoAnswer();
        try
        {
            await input.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (JsonRpcException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return exception.Message;
        }
    }

    private string GetWhyNoAnswer() => $"{Name} does not answer.";

    private sealed record ScreenSize(int Width, int Height);
}
