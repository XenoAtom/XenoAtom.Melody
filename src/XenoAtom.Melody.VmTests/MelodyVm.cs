// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Qemu;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Probe;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Qmp;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// A picture of the screen of a virtual machine.
/// </summary>
/// <param name="Path">The PNG file.</param>
/// <param name="ColorCount">The number of different colors. A screen that shows nothing has one.</param>
/// <param name="Corner">The color of the first pixel, as 0xRRGGBB.</param>
/// <param name="Lines">A hash of each line with text, when it shows the console of the kernel. Two lines with the same text have the same one.</param>
/// <param name="Picture">What it shows, in the form in which <see cref="IGrantedProbe.CaptureAsync"/> gives it.</param>
/// <param name="Pixels">The color of each pixel, as 0xRRGGBB.</param>
public sealed record VmScreenshot(string Path, int ColorCount, int Corner, string[] Lines, ProbePicture Picture, uint[] Pixels);

/// <summary>
/// One QEMU process that runs Melody with the settings of <c>melody-builder dev</c>.
/// </summary>
/// <example>
/// <code>
/// using VmDisk disk = VmDisk.CreateBlank();
/// await using MelodyVm vm = await MelodyVm.StartAsync(new() { Disk = disk });
/// await vm.Console.WaitForAsync("Confirmed active generation");
/// </code>
/// </example>
public sealed class MelodyVm : IAsyncDisposable
{
    private const int MaxStartAttempts = 5;

    // Before the arguments of the test, so that it can have another value.
    private const string ConfirmSoon = "melody.confirm_sec=1";
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(30);
    // Longer than the 3 minutes in which MelodyDevice waits for a copy on trial, so that its message comes first.
    private static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(4);

    // Until the end of the start of the machine.
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    private readonly VmTestFolder _testFolder;
    private readonly QemuRunner _runner;
    private readonly QmpClient _qmp;
    private readonly int _timeoutFactor;
    private readonly MelodyDevice? _device, _newDevice;
    private readonly ForwardedPort[] _forwardedPorts;

    // Ends what waits for the machine, as a power cut does.
    private readonly CancellationTokenSource _ended = new();
    private int _screenshotCount;
    private int _disposed;

    private MelodyVm(VmTestFolder testFolder, string folder, QemuRunner runner, QmpClient qmp, StringBuilder errors, VmOptions options, ForwardedPort[] forwardedPorts, PairingFile pairing, int? toolControlPort)
    {
        _testFolder = testFolder;
        _runner = runner;
        _qmp = qmp;
        _forwardedPorts = forwardedPorts;
        _timeoutFactor = VmRun.Current.TimeoutFactor * (runner.Plan.ResolvedAccelerator == "tcg" ? 6 : 1);
        Folder = folder;
        Func<string?> whyEnded = () => runner.IsRunning ? null : $"QEMU has ended. {ReadErrors(errors)}".TrimEnd();
        Console = new VmConsole(runner.Plan.SerialLogPath, new VmConsole.Settings
        {
            WhyEnded = whyEnded,
            ConnectInputAsync = token => ConnectAsync(runner.Plan.SerialEndpoint, token),
            ExpectPanic = options.ExpectPanic,
            TimeoutFactor = _timeoutFactor,
            CancellationToken = testFolder.CancellationToken,
        });
        if (!HasQemuNetwork(options)) return;
        var known = new KnownDevice { Name = pairing.Name, Address = "127.0.0.1", Port = GetPort(KnownDevice.DefaultPort), MachineKey = pairing.GetMachineKeyHash() };
        if (toolControlPort is not null)
        {
            using var process = Process.GetProcessById(runner.ProcessId!.Value);
            known = known with { Vm = VirtualMachine.Create(process, folder) with { Qmp = $"127.0.0.1:{toolControlPort}", Console = runner.Plan.SerialLogPath } };
        }
        new DeviceStore(testFolder.Home).Save(known);
        var deviceOptions = new MelodyDeviceOptions { Deadline = CallTimeout * _timeoutFactor, GetEnd = Console.DescribeEnd };
        if (options.NewAddress is { } newAddress)
        {
            var @new = known with { Port = forwardedPorts.Single(port => port.VmAddress == newAddress).PcPort };
            deviceOptions = deviceOptions with { FindAt = address => address.ToString() == newAddress ? @new : null };
            _newDevice = new MelodyDevice(@new, testFolder.Key, deviceOptions);
        }
        _device = new MelodyDevice(known, testFolder.Key, deviceOptions);
    }

    /// <summary>
    /// Gets the machine as the tools on this PC see it. It is paired with the test, and can be used at once: the first call waits until <c>melody.devlink</c> runs.
    /// </summary>
    /// <exception cref="InvalidOperationException">The machine has no network.</exception>
    public MelodyDevice Device => _device ?? throw new InvalidOperationException($"This PC does not reach a machine without a network of QEMU.");

    /// <summary>
    /// Gets the machine at its <see cref="VmOptions.NewAddress"/>. It does not answer there before it has this address.
    /// </summary>
    /// <exception cref="InvalidOperationException">The options have no such address.</exception>
    public MelodyDevice NewDevice => _newDevice ?? throw new InvalidOperationException($"The machine needs {nameof(VmOptions)}.{nameof(VmOptions.NewAddress)}.");

    /// <summary>
    /// Gets the serial console.
    /// </summary>
    public VmConsole Console { get; }

    /// <summary>
    /// Gets the folder with the files of this machine.
    /// </summary>
    internal string Folder { get; }

    /// <summary>
    /// Gets the number of the QEMU process, or <see langword="null"/> after the end of the machine.
    /// </summary>
    internal int? ProcessId => _runner.ProcessId;

    /// <summary>
    /// Gets the file with the text of the console. It is complete after the end of the machine.
    /// </summary>
    internal string SerialLogPath => Path.Combine(Folder, "serial.log");

    /// <summary>
    /// Gets the file with the last screen, in the format that QEMU writes. It exists after the end of the machine.
    /// </summary>
    internal string LastScreenPath => Path.Combine(Folder, "screen.ppm");

    /// <summary>
    /// Starts a machine. Waits before that until fewer machines run than <c>MELODY_VM_COUNT</c> allows, which is three to six by default.
    /// </summary>
    /// <param name="options">The options.</param>
    /// <returns>The machine. Its kernel has just started.</returns>
    /// <remarks>A test ends its machine before it starts the next one. Tests that hold one and wait for another could wait for each other.</remarks>
    /// <exception cref="InvalidOperationException">QEMU ended at once, or a machine of this test still runs.</exception>
    /// <exception cref="ArgumentException">A start with UEFI has no disk, or an image that is not on the disk.</exception>
    public static async Task<MelodyVm> StartAsync(VmOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Firmware == VmFirmware.Uefi && (options.Disk is null || options.Image is not null))
            throw new ArgumentException("With UEFI, the machine starts what is on its disk. Create the disk with the image.", nameof(options));
        var testFolder = VmTestFolder.Current;
        if (testFolder.HasRunningVm) throw new InvalidOperationException("A machine of this test still runs. End it before you start another one.");
        var image = options.Image ?? await VmImage.Default;
        options = options with { KernelArguments = [ConfirmSoon, .. options.KernelArguments] };
        if (options.Firmware == VmFirmware.Uefi) await options.Disk!.SetMachineArgumentsAsync(options.KernelArguments);

        await VmRun.Current.Slots.WaitAsync(options.IsLongTest, testFolder.CancellationToken);
        try
        {
            var vm = await StartCoreAsync(options, image, testFolder);
            testFolder.Add(vm);
            return vm;
        }
        catch
        {
            VmRun.Current.Slots.Release();
            throw;
        }
    }

    /// <summary>
    /// Resets the machine, like its reset button. The disk keeps what was written, the memory is lost.
    /// </summary>
    public async Task ResetAsync()
    {
        using var timeout = CreateTimeout(AnswerTimeout * _timeoutFactor);
        await _qmp.SystemResetAsync(timeout.Token);
    }

    /// <summary>
    /// Gets where a port of the machine is on this PC.
    /// </summary>
    /// <param name="vmPort">One of <see cref="VmOptions.ForwardedPorts"/>.</param>
    /// <returns>A port of <c>127.0.0.1</c>. QEMU accepts each connection to it, also when nothing in the machine listens.</returns>
    /// <exception cref="ArgumentException">The options of the machine do not have the port.</exception>
    public int GetPort(int vmPort)
    {
        foreach (var port in _forwardedPorts)
        {
            if (port.VmPort == vmPort) return port.PcPort;
        }

        throw new ArgumentException($"The port {vmPort} is not one of the forwarded ports of this machine.", nameof(vmPort));
    }

    /// <summary>
    /// Pulls the cable out of the network card, or plugs it in again.
    /// </summary>
    /// <param name="isPluggedIn">Whether the cable is in the card.</param>
    /// <exception cref="QmpCommandException">The machine has no network card.</exception>
    public async Task SetCableAsync(bool isPluggedIn)
    {
        using var timeout = CreateTimeout(AnswerTimeout * _timeoutFactor);
        await _qmp.ExecuteAsync("set_link", JsonSerializer.SerializeToElement(new { name = QemuProfileBuilder.NetworkCardName, up = isPluggedIn }), timeout.Token);
    }

    /// <summary>
    /// Reads the hardware clock, which the machine has after a reset. It has full seconds.
    /// </summary>
    public async Task<DateTimeOffset> GetHardwareClockAsync()
    {
        using var timeout = CreateTimeout(AnswerTimeout * _timeoutFactor);
        if (VmRun.Architecture == TargetArchitecture.Arm64)
        {
            // QEMU has no property for this clock. The first register of the PL031 of "virt" has the seconds since 1970: "0000000009010000: 0x694aa1b2".
            var register = await _qmp.ExecuteAsync("human-monitor-command", JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["command-line"] = "xp /1wx 0x09010000" }), timeout.Token);
            return DateTimeOffset.FromUnixTimeSeconds(Convert.ToUInt32(register.GetString()!.Split(':')[1].Trim(), 16));
        }

        var time = await _qmp.ExecuteAsync("qom-get", JsonSerializer.SerializeToElement(new { path = "/machine", property = "rtc-time" }), timeout.Token);
        return new DateTimeOffset(1900 + Get("tm_year"), 1 + Get("tm_mon"), Get("tm_mday"), Get("tm_hour"), Get("tm_min"), Get("tm_sec"), TimeSpan.Zero);

        int Get(string name) => time.GetProperty(name).GetInt32();
    }

    /// <summary>
    /// Presses the power button. System stops everything and switches the machine off. Nobody notices the button before <c>melody.input</c> runs, so this waits for it. Without a network of QEMU, this PC cannot
    /// know that, and the test presses it again until the machine ends.
    /// </summary>
    public async Task PressPowerButtonAsync()
    {
        if (_device is not null) await WaitForInputDeviceAsync("buttons");
        using var timeout = CreateTimeout(AnswerTimeout * _timeoutFactor);
        await _qmp.SystemPowerdownAsync(timeout.Token);
    }

    /// <summary>
    /// Presses keys of the keyboard of the machine together, and releases them.
    /// </summary>
    /// <param name="keys">The names of the keys in QEMU, such as <c>alt</c> and <c>tab</c>.</param>
    public async Task PressKeysAsync(params string[] keys)
    {
        await WaitForInputDeviceAsync("keyboard");
        using var timeout = CreateTimeout(AnswerTimeout * _timeoutFactor);
        await _qmp.SendInputEventsAsync(QmpKeyMapper.CreateKeyCombo(keys), cancellationToken: timeout.Token);
    }

    /// <summary>
    /// Waits until the machine reads a device of the user.
    /// </summary>
    /// <param name="kind">The <see cref="InputDevice.Kind"/>.</param>
    private async Task WaitForInputDeviceAsync(string kind)
    {
        using var timeout = CreateTimeout(CallTimeout * _timeoutFactor);
        while (!Array.Exists(await Open<IInput>().ListDevicesAsync(timeout.Token), device => device.Kind == kind)) await Task.Delay(20, timeout.Token);
    }

    /// <summary>
    /// Plugs a USB device in. The machine needs <see cref="VmOptions.HasUsb"/>.
    /// </summary>
    /// <param name="driver">The name of the device in QEMU, such as <c>usb-mouse</c>.</param>
    public async Task AddUsbDeviceAsync(string driver)
    {
        using var timeout = CreateTimeout(AnswerTimeout * _timeoutFactor);
        await _qmp.ExecuteAsync("device_add", JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["driver"] = driver, ["bus"] = "xhci.0" }), timeout.Token);
    }

    /// <summary>
    /// Types a command and Enter on the keyboard that was plugged in last. The kernel keeps the keys until somebody reads them.
    /// </summary>
    /// <param name="command">Lowercase letters.</param>
    public async Task TypeAsync(string command)
    {
        using var timeout = CreateTimeout(AnswerTimeout * _timeoutFactor);
        foreach (var key in command.Select(static letter => letter.ToString()).Append("ret"))
        {
            await _qmp.SendInputEventsAsync(new QmpInputEvent[] { new QmpKeyEvent(QmpKeyValue.FromQCode(key), down: true), new QmpKeyEvent(QmpKeyValue.FromQCode(key), down: false) }, cancellationToken: timeout.Token);

            // A USB keyboard tells its keys only every few milliseconds, and QEMU keeps no more than 16.
            await Task.Delay(20, timeout.Token);
        }
    }

    /// <summary>
    /// Waits until the machine has switched itself off.
    /// </summary>
    /// <param name="limit">How long it may take.</param>
    /// <exception cref="AssertFailedException">It still runs. The message has the last lines of the console.</exception>
    public async Task WaitForPowerOffAsync(TimeSpan limit)
    {
        limit *= _timeoutFactor;
        var clock = Stopwatch.StartNew();
        while (_runner.IsRunning)
        {
            if (clock.Elapsed > limit) throw new AssertFailedException($"The machine still runs after {limit.TotalSeconds:0} s.{Environment.NewLine}{Console.LastLines()}");
            await Task.Delay(50, _testFolder.CancellationToken);
        }
    }

    /// <summary>
    /// Reads the log of a boot as text.
    /// </summary>
    /// <param name="boot">0 for the running boot, -1 for the one before.</param>
    /// <param name="warningsOnly">Whether to leave out the messages below a warning.</param>
    /// <returns>How the boot has ended, and then the latest 1000 messages of PID 1, System, the kernel and the services.</returns>
    /// <exception cref="OperationCanceledException">The machine did not answer.</exception>
    /// <exception cref="JsonRpcException">The log does not know the boot, or QEMU has ended. The message then has the last lines of the console.</exception>
    public async Task<string> LogsAsync(int boot = 0, bool warningsOnly = false)
    {
        using var timeout = CreateTimeout(CallTimeout * _timeoutFactor);
        var log = Open<ILog>();
        while (true)
        {
            try
            {
                var text = new StringBuilder();
                await foreach (var known in log.ListBootsAsync(timeout.Token))
                {
                    if (known.Boot == boot) text.Append(boot == 0 ? "This boot is running." : known.Ended is null ? "This boot did not end normally." : "This boot ended normally.").Append('\n');
                }
                await foreach (var entry in log.QueryAsync(new LogQuery(boot, warningsOnly ? LogLevel.Warn : LogLevel.Trace, Count: 1000), timeout.Token))
                    text.Append(SystemLog.Format((long)entry.Uptime.TotalMilliseconds, entry.Level, entry.Component, entry.Logger, entry.EventId == 0 ? null : $"{entry.EventId}", entry.Text, entry.Exception)).Append('\n');
                return text.ToString();
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Unavailable)
            {
                // The connection was one of the boot before.
                await Task.Delay(50, timeout.Token);
            }
        }
    }

    /// <summary>
    /// Gets a client for a service of the machine, with all permissions. It can be used at once: the first call waits until <c>melody.devlink</c> runs.
    /// </summary>
    /// <typeparam name="T">The interface of the contract. Its methods cannot send descriptors.</typeparam>
    /// <returns>The client. It goes on after the service, System or the machine has started again.</returns>
    /// <exception cref="InvalidOperationException">The machine has no network.</exception>
    public T Open<T>() where T : class => Device.Open<T>();

    /// <summary>
    /// Installs an image over the network, as <c>melody update</c> does: <c>melody.update</c> has System write the copy of the system that does not run, the machine
    /// restarts to try it, and the PC confirms it. The kernel parameters of the test are in <c>machine.cfg</c>, so the new copy has them too.
    /// </summary>
    /// <param name="image">The image.</param>
    /// <param name="extraArguments">Kernel parameters to add to the command line of the image, or <see langword="null"/>. The image then has no signature, which only a development image accepts.</param>
    /// <returns>The copies after it, and the time of each part.</returns>
    /// <exception cref="OperationCanceledException">It took too long, or the machine has ended.</exception>
    /// <exception cref="MelodyDeviceException">The machine refuses the image, or the new copy does not work.</exception>
    public Task<ImageUpdate> UpdateAsync(VmImage image, string? extraArguments = null) => UpdateAsync(extraArguments is null ? image.Folder : image.Copy(extraArguments));

    /// <summary>
    /// Installs the image of a folder over the network, as <c>melody update</c> does.
    /// </summary>
    /// <param name="folder">A folder with <c>image.json</c> and the files that it describes.</param>
    /// <returns>The copies after it, and the time of each part.</returns>
    /// <exception cref="OperationCanceledException">It took too long, or the machine has ended.</exception>
    /// <exception cref="MelodyDeviceException">The machine refuses the image, or the new copy does not work.</exception>
    public async Task<ImageUpdate> UpdateAsync(string folder)
    {
        using var timeout = CreateTimeout(UpdateTimeout * _timeoutFactor);
        return await Device.InstallImageAsync(folder, cancellationToken: timeout.Token);
    }

    /// <summary>
    /// Tells the copy of the system on trial that the PC reaches it, as <c>melody update</c> does after the restart. Without it, a trial that waits for the PC fails.
    /// It tries again until <c>melody.update</c> answers.
    /// </summary>
    /// <exception cref="OperationCanceledException">It took too long, or the machine has ended.</exception>
    public async Task ConfirmCopyAsync()
    {
        using var timeout = CreateTimeout(CallTimeout * _timeoutFactor);
        while (true)
        {
            try
            {
                await Open<IUpdate>().ConfirmAsync(timeout.Token);
                return;
            }
            catch (JsonRpcException)
            {
                // The service does not run yet.
                await Task.Delay(100, timeout.Token);
            }
        }
    }

    /// <summary>
    /// Takes a picture of the screen.
    /// </summary>
    /// <returns>The picture, in the folder of the test.</returns>
    public async Task<VmScreenshot> ScreenshotAsync()
    {
        using var timeout = CreateTimeout(AnswerTimeout * _timeoutFactor);
        var path = Path.Combine(Folder, $"screenshot-{++_screenshotCount}.png");
        var screen = Path.ChangeExtension(path, ".ppm");
        await _qmp.ScreendumpAsync(screen, cancellationToken: timeout.Token);
        var pixels = await File.ReadAllBytesAsync(screen, timeout.Token);
        File.Delete(screen);
        await File.WriteAllBytesAsync(path, PpmToPngConverter.Convert(pixels), timeout.Token);
        return Describe(path, pixels);
    }

    /// <summary>
    /// Reads the cursor that the virtual card has given to QEMU. No picture of QEMU contains it.
    /// </summary>
    /// <returns>The last cursor. QEMU does not say whether it is hidden now.</returns>
    /// <exception cref="InvalidOperationException">The machine was started without <see cref="VmOptions.HasVnc"/>.</exception>
    public async Task<QemuCursor> ReadCursorAsync()
    {
        if (VncPort is not { } port) throw new InvalidOperationException($"The machine needs {nameof(VmOptions)}.{nameof(VmOptions.HasVnc)}.");
        using var timeout = CreateTimeout(AnswerTimeout * _timeoutFactor);
        await using var stream = await ConnectAsync($"127.0.0.1:{port}", timeout.Token);
        return await QemuCursor.ReadAsync(stream, timeout.Token);
    }

    /// <summary>Cuts power before cleanup. Taking a final screenshot and closing the connections first could let an installation finish.</summary>
    internal Task CutPowerAsync() => _runner.StopAsync(TimeSpan.FromSeconds(30));

    /// <summary>
    /// Ends the machine and releases its resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _ended.CancelAsync();
        try
        {
            try
            {
                await TryKeepLastScreenAsync();
                if (_device is not null) await _device.DisposeAsync();
                if (_newDevice is not null) await _newDevice.DisposeAsync();
                await _qmp.DisposeAsync();
                await Console.DisposeAsync();
            }
            finally
            {
                await _runner.StopAsync(TimeSpan.FromSeconds(30));
                await _runner.DisposeAsync();
            }

            KeepSerialLog();
        }
        finally
        {
            VmRun.Current.Slots.Release();
        }
    }

    private int? VncPort { get; init; }

    internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    private static async Task<MelodyVm> StartCoreAsync(VmOptions options, VmImage image, VmTestFolder testFolder)
    {
        for (var attempt = 1; ; attempt++)
        {
            var isUefi = options.Firmware == VmFirmware.Uefi;
            var directFirmware = options.Firmware == VmFirmware.DirectWithVariables
                ? QemuFirmwareLocator.FindFirmware(VmRun.Architecture, QemuProfileOptions.DetectCurrentHostPlatform(), QemuProfileBuilder.FindQemuExecutable(VmRun.Architecture))
                    ?? throw new InvalidOperationException("QEMU has no UEFI firmware here.")
                : null;
            var folder = testFolder.NewVmFolder();
            int[] vmPorts = HasQemuNetwork(options) ? [.. options.ForwardedPorts.Union([KnownDevice.DefaultPort])] : [.. options.ForwardedPorts];
            int controlPortCount = 2 + (options.IsVirtualForTools ? 1 : 0) + (options.HasVnc ? 1 : 0); // QMP, the console, QMP for the tools, and VNC
            var ports = options.FindPorts(controlPortCount + vmPorts.Length + (options.NewAddress is null ? 0 : 1));
            ForwardedPort[] forwardedPorts = [.. vmPorts.Select((port, index) => new ForwardedPort(ports[controlPortCount + index], port) { VmAddress = options.Address })];
            if (options.NewAddress is not null) forwardedPorts = [.. forwardedPorts, new ForwardedPort(ports[^1], KnownDevice.DefaultPort) { VmAddress = options.NewAddress }];
            int? toolControlPort = options.IsVirtualForTools ? ports[2] : null;
            int? vncPort = options.HasVnc ? ports[controlPortCount - 1] : null;
            var pairing = testFolder.Pair();
            var devOptions = VmRun.Current.CreateOptions(Path.GetDirectoryName(image.Files.KernelPath)!);
            devOptions.VmStateDirectory = folder;
            devOptions.DiskImagePath = options.Disk?.Path;
            devOptions.UseUefiDiskBoot = isUefi;
            if (!isUefi) devOptions.ExtraKernelArguments = string.Join(' ', options.KernelArguments);
            devOptions.MemoryMiB = options.MemoryMiB;
            devOptions.CpuCount = options.CpuCount;
            devOptions.Network = options.Network;
            (devOptions.QmpPort, devOptions.SerialPort) = (ports[0], ports[1]);

            var reason = new StringWriter();
            var files = isUefi ? image.Files with { UefiDiskPath = options.Disk!.Path } : image.Files;
            var launch = await MelodyDevOrchestrator.PrepareLaunchAsync(devOptions, files, TextWriter.Null, reason, VmRun.Log, testFolder.CancellationToken, profile =>
            {
                if (options.Disk is not { HasPairing: true }) profile.PairingFilePath = testFolder.PairingPath;
                profile.HasUsbController = options.HasUsb;
                profile.PrefersDisk = !options.FirmwareChoosesDisk;
                profile.HasUsbInput = options.HasUsbInput;
                profile.HasSerialPort = options.HasSerialPort;
                profile.NetworkCards = options.Cards;
                profile.Wire = options.Wire?.Ports;
                profile.HasGraphicsCard = options.HasGraphicsCard;
                profile.VgaCard = options.VgaCard;
                profile.ForwardedPorts = forwardedPorts;
                profile.StartTime = options.StartTime;
                if (options.Disk is { } disk) (profile.DiskImageFormat, profile.DiskBus, profile.DiskSpeed) = (disk.Format, disk.Bus, disk.Speed);
                if (options.SecondDisk is { } secondDisk) (profile.SecondDiskImagePath, profile.SecondDiskImageFormat, profile.SecondDiskBus, profile.SecondDiskSpeed) = (secondDisk.Path, secondDisk.Format, secondDisk.Bus, secondDisk.Speed);
                if (isUefi) profile.FirmwareVarsPath = options.Disk!.FirmwareVarsPath;
                if (directFirmware is not null) (profile.FirmwareCodePath, profile.FirmwareVarsPath) = (directFirmware.CodePath, QemuFirmwareLocator.GetVmVarsPath(profile.VmStateDirectory!));
            }) ?? throw new InvalidOperationException(reason.ToString());

            // The runner starts with new variables each time. Those of a disk survive the end of QEMU, as its content.
            if (isUefi) options.Disk!.PrepareFirmware(launch.Firmware!);
            var errors = new StringBuilder();
            string[] toolArguments = toolControlPort is null ? [] : ["-chardev", $"socket,id=tools,host=127.0.0.1,port={toolControlPort},server=on,wait=off", "-mon", "chardev=tools,mode=control"];
            string[] vncArguments = vncPort is null ? [] : ["-vnc", $"127.0.0.1:{vncPort - QemuCursor.FirstVncPort}"];
            var plan = launch.Plan with { Arguments = [.. launch.Plan.Arguments, .. toolArguments, .. vncArguments] };
            var runner = new QemuRunner(plan) { FirmwareTemplate = isUefi ? null : directFirmware ?? launch.Firmware };
            try
            {
                runner.Start(onStandardError: line => { lock (errors) errors.AppendLine(line); });
                if (await TryConnectQmpAsync(runner, testFolder.CancellationToken) is { } qmp) return new MelodyVm(testFolder, folder, runner, qmp, errors, options, forwardedPorts, pairing, toolControlPort) { VncPort = vncPort };

                var exitCode = await runner.WaitForExitAsync(testFolder.CancellationToken);
                var message = ReadErrors(errors);
                if (attempt == MaxStartAttempts || !IsPortTaken(message))
                    throw new InvalidOperationException($"QEMU ended with exit code {exitCode} before the machine started. {message}");
            }
            catch
            {
                await runner.DisposeAsync();
                throw;
            }

            await runner.DisposeAsync();
        }
    }

    /// <summary>
    /// Finds ports that nobody uses. Another program can take one before QEMU does.
    /// </summary>
    internal static int[] FindFreePorts(int count)
    {
        var listeners = Enumerable.Range(0, count).Select(static _ => new TcpListener(IPAddress.Loopback, 0)).ToArray();
        try
        {
            foreach (var listener in listeners) listener.Start();
            return [.. listeners.Select(static listener => ((IPEndPoint)listener.LocalEndpoint).Port)];
        }
        finally
        {
            foreach (var listener in listeners) listener.Dispose();
        }
    }

    private static bool HasQemuNetwork(VmOptions options) => options.Network is VmNetwork.PcOnly or VmNetwork.Full;

    private static bool IsPortTaken(string errors)
        => errors.Contains("Failed to find an available port", StringComparison.Ordinal) || errors.Contains("Failed to bind socket", StringComparison.Ordinal) ||
           errors.Contains("Could not set up host forwarding rule", StringComparison.Ordinal);

    // Returns null when QEMU has ended.
    private static async Task<QmpClient?> TryConnectQmpAsync(QemuRunner runner, CancellationToken cancellationToken)
    {
        var plan = runner.Plan;
        var clock = Stopwatch.StartNew();
        while (runner.IsRunning)
        {
            // When another machine took the port first, that one can accept the connection and never answer. This QEMU ends then.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            QmpClient? qmp = null;
            try
            {
                var connection = Path.IsPathFullyQualified(plan.QmpEndpoint)
                    ? QmpClient.ConnectUnixAsync(plan.QmpEndpoint, cancellationToken: timeout.Token)
                    : QmpClient.ConnectTcpAsync("127.0.0.1", IPEndPoint.Parse(plan.QmpEndpoint).Port, cancellationToken: timeout.Token);
                while (!connection.IsCompleted && runner.IsRunning) await Task.WhenAny(connection, Task.Delay(20, cancellationToken));
                if (!connection.IsCompleted) await timeout.CancelAsync();
                qmp = await connection;

                // Or it answers, and this QEMU ends without its serial log.
                while (runner.IsRunning && !File.Exists(plan.SerialLogPath)) await Task.Delay(10, timeout.Token);
                if (runner.IsRunning)
                {
                    var connected = qmp;
                    qmp = null;
                    return connected;
                }
            }
            catch (Exception exception) when (exception is QmpException ||
                                              (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                if (clock.Elapsed > StartTimeout) throw new TimeoutException($"QEMU did not answer within {StartTimeout.TotalSeconds:0} s.", exception);
            }
            finally
            {
                if (qmp is not null) await qmp.DisposeAsync();
            }

            await Task.Delay(10, cancellationToken);
        }

        return null;
    }

    private async Task<Stream> ConnectAsync(string endpoint, CancellationToken cancellationToken)
    {
        EndPoint address = Path.IsPathFullyQualified(endpoint) ? new UnixDomainSocketEndPoint(endpoint) : IPEndPoint.Parse(endpoint);
        var socket = new Socket(address.AddressFamily, SocketType.Stream, address is IPEndPoint ? ProtocolType.Tcp : ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(address, cancellationToken);
            Console.ThrowIfEnded(); // Another program can have the port of a QEMU that ended.
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (Exception exception)
        {
            socket.Dispose();
            if (exception is SocketException) Console.ThrowIfEnded();
            throw;
        }
    }

    private static string ReadErrors(StringBuilder errors)
    {
        lock (errors) return errors.ToString().Trim();
    }

    // Three lines: P6, the width and the height, and the largest value. Then there are three bytes for each pixel.
    private static VmScreenshot Describe(string path, ReadOnlySpan<byte> screen)
    {
        var header = screen;
        for (var line = 0; line < 3; line++) screen = screen[(screen.IndexOf((byte)'\n') + 1)..];
        var size = Encoding.ASCII.GetString(header[..^screen.Length]).Split('\n')[1].Split(' ');
        var picture = new ProbePicture(int.Parse(size[0]), int.Parse(size[1]), Convert.ToHexString(SHA256.HashData(screen)));

        const int letterHeight = 16; // In the font of the kernel
        var lines = new List<string>();
        for (var rest = screen; rest.Length > 0;)
        {
            var line = rest[..Math.Min(rest.Length, letterHeight * picture.Width * 3)];
            if (line.ContainsAnyExcept((byte)0)) lines.Add(Convert.ToHexString(SHA256.HashData(line)));
            rest = rest[line.Length..];
        }

        var pixels = new uint[screen.Length / 3];
        for (var i = 0; i < pixels.Length; i++) pixels[i] = (uint)(screen[3 * i] << 16 | screen[3 * i + 1] << 8 | screen[3 * i + 2]);
        return new VmScreenshot(path, pixels.Distinct().Count(), (int)pixels[0], lines.ToArray(), picture, pixels);
    }

    private CancellationTokenSource CreateTimeout(TimeSpan timeout)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(_testFolder.CancellationToken, _ended.Token);
        source.CancelAfter(timeout);
        return source;
    }

    // Nobody knows yet whether the test passes, so the end of each machine keeps its screen.
    private async Task TryKeepLastScreenAsync()
    {
        if (!_runner.IsRunning) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _qmp.ScreendumpAsync(LastScreenPath, cancellationToken: timeout.Token);
        }
        catch (Exception exception) when (exception is OperationCanceledException or QmpException or ObjectDisposedException)
        {
            // The console is still there to explain a failure.
        }
    }

    // On Linux and macOS, the folder of the sockets is elsewhere when the path of this one is too long for them.
    private void KeepSerialLog()
    {
        var stateFolder = _runner.Plan.VmStateDirectory;
        if (string.Equals(stateFolder, Folder, StringComparison.OrdinalIgnoreCase)) return;
        _ = Console.Text;
        if (File.Exists(_runner.Plan.SerialLogPath)) File.Copy(_runner.Plan.SerialLogPath, SerialLogPath, overwrite: true);
        VmTestFolder.Delete(stateFolder);
    }
}
