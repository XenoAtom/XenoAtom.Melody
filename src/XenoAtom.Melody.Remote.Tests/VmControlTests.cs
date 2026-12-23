// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Qmp.Tests;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>A virtual machine whose QEMU is a fake: another process that waits, and a control port of the test.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class VmControlTests
{
    private readonly ConcurrentQueue<string> _commands = new();
    private bool _writesPng = true;
    private Action? _onPowerButton;

    public required TestContext TestContext { get; init; }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task APicture_IsAPng_AndItsPixelsAreThePlacesOfThePointer(bool writesPng)
    {
        _writesPng = writesPng;
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await using MockQmpServer qemu = CreateQemu(null);
        await using MelodyDevice device = CreateVm(machine, qemu, Process.GetCurrentProcess());
        ScreenCapture capture = await device.CaptureScreenAsync(TestContext.CancellationToken);
        Assert.AreEqual((4, 2), (capture.Width, capture.Height));
        Assert.AreSequenceEqual(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, capture.Png[..4]);
        _commands.Clear();

        await device.SendPointerAsync(new PointerInput(PointerAction.Drag, 0, 0) { ToX = 3, ToY = 1, Button = PointerButton.Right });
        Assert.AreSequenceEqual(["abs x 0, abs y 0", "btn right True", "abs x 32767, abs y 32767", "btn right False"], _commands);
        _commands.Clear();
        await device.SendPointerAsync(new PointerInput(PointerAction.Scroll, 0, 0) { Steps = -2 });
        Assert.AreSequenceEqual(["abs x 0, abs y 0", "btn wheel-up True", "btn wheel-up False", "btn wheel-up True", "btn wheel-up False"], _commands);
        _commands.Clear();
        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.SendPointerAsync(new PointerInput(PointerAction.Click, 4, 0)));
        Assert.Contains("4 x 2 pixels", error.Message);
        Assert.IsEmpty(_commands);
    }

    [TestMethod]
    public async Task ThePointer_FindsTheSizeOfTheScreenByItself()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await using MockQmpServer qemu = CreateQemu(null);
        await using MelodyDevice device = CreateVm(machine, qemu, Process.GetCurrentProcess());
        await device.SendPointerAsync(new PointerInput(PointerAction.DoubleClick, 3, 1));
        Assert.AreSequenceEqual(["screendump png", "abs x 32767, abs y 32767", "btn left True", "btn left False", "btn left True", "btn left False"], _commands);
    }

    [TestMethod]
    public async Task Keys_AreAllReleased_AtTheEndOfEachBatch()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await using MockQmpServer qemu = CreateQemu(null);
        await using MelodyDevice device = CreateVm(machine, qemu, Process.GetCurrentProcess());
        await device.SendKeysAsync(["ctrl", "enter"]);
        Assert.AreEqual("key ctrl True, key ret True, key ret False, key ctrl False", _commands.Single());
        _commands.Clear();
        await device.SendKeysAsync(["shift"], KeyAction.Down);
        Assert.AreEqual("key shift True", _commands.Single());
        _commands.Clear();

        await device.TypeAsync(new string('A', 100));
        Assert.IsGreaterThan(1, _commands.Count);
        foreach (string batch in _commands) Assert.AreEqual(batch.Split("True").Length, batch.Split("False").Length);
        Assert.AreEqual(100, _commands.Sum(static batch => batch.Split("key a True").Length - 1));

        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.TypeAsync("é"));
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.SendKeysAsync(["no key!"]));
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.SendKeysAsync([]));
    }

    [TestMethod]
    public async Task AMachine_StopsItsServicesFirst()
    {
        using Process process = StartProcess();
        var services = new FakeServices(new FakeLog()) { OnPowerOff = process.Kill };
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: services);
        await using MockQmpServer qemu = CreateQemu(process);
        await using MelodyDevice device = CreateVm(machine, qemu, process);
        await device.StopVmAsync(TestContext.CancellationToken);
        Assert.AreEqual("power off", services.Calls.Single());
        Assert.IsEmpty(_commands);
        Assert.IsFalse(device.Device.IsPossible);
        await device.StopVmAsync(TestContext.CancellationToken); // It has stopped already.

        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.ResetVmAsync());
        Assert.Contains("melody vm start", error.NextStep);
    }

    /// <summary>To end QEMU while the machine stops would be a power cut.</summary>
    [TestMethod]
    public async Task AMachineWhoseAnswerIsLost_StopsByItself()
    {
        using Process process = StartProcess();
        var services = new FakeServices(new FakeLog());
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: services);
        services.LosesAnswer = async () =>
        {
            await machine.Server.StopAsync(new CancellationToken(canceled: true));
            await Task.Delay(1000);
            process.Kill();
        };
        await using MockQmpServer qemu = CreateQemu(process);
        await using MelodyDevice device = CreateVm(machine, qemu, process);
        await device.StopVmAsync(TestContext.CancellationToken);
        Assert.AreEqual("power off", services.Calls.Single());
        Assert.IsEmpty(_commands);
        Assert.IsFalse(device.Device.IsPossible);
    }

    /// <summary>A machine that still starts does not answer, and nobody in it reads the power button yet. A power cut would count as a failed start.</summary>
    [TestMethod]
    public async Task AMachineThatStarts_SwitchesItselfOff_WhenItReadsThePowerButton()
    {
        using Process process = StartProcess();
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await machine.Server.StopAsync(new CancellationToken(canceled: true));
        await using MockQmpServer qemu = CreateQemu(process);
        await using MelodyDevice device = CreateVm(machine, qemu, process);
        _onPowerButton = () =>
        {
            if (_commands.Count == 2) process.Kill();
        };
        await device.StopVmAsync(TestContext.CancellationToken);
        Assert.AreSequenceEqual(["system_powerdown", "system_powerdown"], _commands);
    }

    [TestMethod]
    public async Task AMachineThatDoesNotAnswer_IsStoppedByQemu()
    {
        using Process process = StartProcess();
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await machine.Server.StopAsync(new CancellationToken(canceled: true));
        await using MockQmpServer qemu = CreateQemu(process);
        await using MelodyDevice device = CreateVm(machine, qemu, process, maxShutdown: 0.5);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken))
        {
            Task reset = device.ResetVmAsync(stop.Token);
            while (_commands.IsEmpty) await Task.Delay(20, TestContext.CancellationToken);
            Assert.IsFalse(reset.IsCompleted); // It waits for a machine that never answers.
            await stop.CancelAsync();
            await Assert.ThrowsAsync<Exception>(() => reset);
        }
        await device.StopVmAsync(TestContext.CancellationToken);
        Assert.AreSequenceEqual(["system_reset", "system_powerdown", "quit"], _commands);
    }

    [TestMethod]
    public async Task AMachine_StartsAgain_WithWhatStartedIt()
    {
        string folder = Directory.CreateTempSubdirectory("melody-vm-").FullName;
        try
        {
            var store = new DeviceStore(folder);
            MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => MelodyDevice.StartVmAsync(store));
            Assert.Contains("knows no virtual machine", error.Message);

            (string program, string[] arguments) = OperatingSystem.IsWindows() ? (Path.Combine(Environment.SystemDirectory, "PING.EXE"), ["-n", "60", "127.0.0.1"]) : ("/bin/sleep", new[] { "60" });
            var ended = new KnownDevice
            {
                Name = "vm", Address = "127.0.0.1", Port = 1, MachineKey = new string('0', 64),
                Vm = new VirtualMachine { ProcessId = int.MaxValue, Started = default, Folder = folder, Program = program, Arguments = arguments },
            };
            store.Save(ended);
            KnownDevice[] all = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => MelodyDevice.StartVmAsync(new DeviceStore(folder), cancellationToken: TestContext.CancellationToken)));
            KnownDevice started = store.Find("vm")!;
            foreach (KnownDevice other in all.Where(device => device.Vm!.ProcessId != started.Vm!.ProcessId)) Process.GetProcessById(other.Vm!.ProcessId).Kill();
            foreach (KnownDevice device in all) Assert.AreEqual(started, device, "Several programs start it at the same moment, and it starts once.");
            using Process process = Process.GetProcessById(started.Vm!.ProcessId);
            try
            {
                Assert.IsTrue(store.Find("vm")!.IsPossible);
                Assert.AreEqual(process.Id, (await MelodyDevice.StartVmAsync(store, "vm")).Vm!.ProcessId); // It runs already.
            }
            finally
            {
                process.Kill();
            }
            await process.WaitForExitAsync(TestContext.CancellationToken);

            // A program that ends at once, with a reason.
            store.Save(ended with { Vm = ended.Vm with { Arguments = ["--wrong-option"] } });
            error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => MelodyDevice.StartVmAsync(store));
            Assert.Contains("ended with the code 1", error.Message);
            Assert.Contains(File.ReadAllLines(Path.Combine(folder, "qemu.log")).Last(static line => line.Trim().Length > 0).Trim(), error.Message);
            Assert.IsFalse(store.Find("vm")!.IsPossible);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public async Task ACancelledStart_KeepsTheStartedProcessKnown()
    {
        string folder = Directory.CreateTempSubdirectory("melody-vm-cancel-").FullName;
        Process? process = null;
        try
        {
            // This program stands in for QEMU and records only its own pid, so cleanup never touches another process.
            string project = Path.Combine(folder, "FakeQemu.csproj"), pidFile = Path.Combine(folder, "pid.txt");
            File.WriteAllText(project, """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework><OutputType>Exe</OutputType></PropertyGroup></Project>""");
            File.WriteAllText(Path.Combine(folder, "Program.cs"), """
                System.IO.File.WriteAllText(args[0], System.Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                System.Threading.Thread.Sleep(30000);
                """);
            using (Process build = Process.Start(new ProcessStartInfo("dotnet", ["build", project, "-c", "Release", "--nologo", "-v:q"])
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
            })!)
            {
                Task<string> output = build.StandardOutput.ReadToEndAsync(), error = build.StandardError.ReadToEndAsync();
                await build.WaitForExitAsync(TestContext.CancellationToken);
                Assert.AreEqual(0, build.ExitCode, $"{await output}\n{await error}");
            }
            string program = Path.Combine(folder, "bin", "Release", "net11.0", OperatingSystem.IsWindows() ? "FakeQemu.exe" : "FakeQemu");
            var store = new DeviceStore(folder);
            store.Save(new KnownDevice
            {
                Name = "vm", Address = "127.0.0.1", Port = 1, MachineKey = new string('0', 64),
                Vm = new VirtualMachine { ProcessId = int.MaxValue, Started = default, Folder = folder, Program = program, Arguments = [pidFile] },
            });
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var stop = new CancellationTokenSource();
            Task<KnownDevice> start = MelodyDevice.StartVmAsync(store, cancellationToken: stop.Token);
            string log = Path.Combine(folder, "qemu.log");
            while (!File.Exists(log)) await Task.Delay(1, timeout.Token);
            await stop.CancelAsync();

            while (!File.Exists(pidFile)) await Task.Delay(10, timeout.Token);
            string pid;
            while (!int.TryParse(pid = File.ReadAllText(pidFile).Trim(), out _)) await Task.Delay(10, timeout.Token);
            process = Process.GetProcessById(int.Parse(pid, System.Globalization.CultureInfo.InvariantCulture));
            await Assert.ThrowsAsync<OperationCanceledException>(() => start);
            Assert.AreEqual(process.Id, store.Find("vm")!.Vm!.ProcessId, "A cancelled wait must not leave an unregistered process.");
            Assert.IsTrue(store.Find("vm")!.IsPossible);
        }
        finally
        {
            if (process is not null)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(TestContext.CancellationToken);
                process.Dispose();
            }
            Directory.Delete(folder, recursive: true);
        }
    }

    [TestMethod]
    public async Task AMachineOfSomebodyElse_IsNotTouched()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await machine.Device.Open<IDevlink>().ClaimAsync("an agent", 5);
        await using MockQmpServer qemu = CreateQemu(null);
        await using MelodyDevice device = CreateVm(machine, qemu, Process.GetCurrentProcess());
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.ResetVmAsync());
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.StopVmAsync());
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.TypeAsync("a"));
        Assert.IsEmpty(_commands);
        await device.CaptureScreenAsync(TestContext.CancellationToken); // To look changes nothing.
    }

    [TestMethod]
    public async Task AConsole_IsReadInParts()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await using MockQmpServer qemu = CreateQemu(null);
        await using MelodyDevice device = CreateVm(machine, qemu, Process.GetCurrentProcess());
        string path = device.Device.Vm!.Console!;
        Assert.ThrowsExactly<MelodyDeviceException>(() => device.ReadConsole(0));
        File.WriteAllText(path, "aé€b"); // 1, 2, 3 and 1 bytes.
        Assert.AreEqual(new ConsoleText("aé", 3, true), device.ReadConsole(0, maxLength: 5));
        Assert.AreEqual(new ConsoleText("€b", 7, false), device.ReadConsole(3));
        Assert.AreEqual(new ConsoleText("", 7, false), device.ReadConsole(7));
        Assert.AreEqual(new ConsoleText("b", 7, false), device.ReadConsole(-2));
        File.WriteAllBytes(path, "ab"u8.ToArray());
        Assert.AreEqual(new ConsoleText("ab", 2, false), device.ReadConsole(7)); // The machine has started again.

        MelodyDeviceException error = Assert.ThrowsExactly<MelodyDeviceException>(() => machine.Device.ReadConsole(0));
        Assert.Contains("not a virtual machine", error.Message);
    }

    private static MelodyDevice CreateVm(PairedMachine machine, MockQmpServer qemu, Process process, double maxShutdown = 20) => new(machine.Known with
    {
        Vm = VirtualMachine.Create(process, machine.Folder) with { Qmp = qemu.EndPoint.ToString(), Console = Path.Combine(machine.Folder, "console.log") },
    }, machine.Key) { MaxShutdown = TimeSpan.FromSeconds(maxShutdown) };

    private MockQmpServer CreateQemu(Process? process) => new(async (connection, command, id, arguments, token) =>
    {
        switch (command)
        {
            case "screendump":
                string? format = arguments!.Value.TryGetProperty("format", out JsonElement value) ? value.GetString() : null;
                if (format == "png" && !_writesPng)
                {
                    await connection.SendErrorAsync(id, "GenericError", "PNG is not possible", token);
                    return;
                }
                _commands.Enqueue($"screendump {format ?? "ppm"}");
                byte[] ppm = [.. "P6\n4 2\n255\n"u8, .. new byte[4 * 2 * 3]];
                await File.WriteAllBytesAsync(arguments.Value.GetProperty("filename").GetString()!, format == "png" ? XenoAtom.Qmp.PpmToPngConverter.Convert(ppm) : ppm, token);
                break;
            case "input-send-event":
                _commands.Enqueue(string.Join(", ", arguments!.Value.GetProperty("events").EnumerateArray().Select(Describe)));
                break;
            default:
                _commands.Enqueue(command);
                if (command == "quit") process!.Kill();
                if (command == "system_powerdown") _onPowerButton?.Invoke();
                break;
        }
        await connection.SendReturnAsync(id, "{}", token);
    });

    private static string Describe(JsonElement input)
    {
        string type = input.GetProperty("type").GetString()!;
        JsonElement data = input.GetProperty("data");
        return type switch
        {
            "abs" => $"abs {data.GetProperty("axis").GetString()} {data.GetProperty("value").GetInt32()}",
            "btn" => $"btn {data.GetProperty("button").GetString()} {data.GetProperty("down").GetBoolean()}",
            _ => $"{type} {data.GetProperty("key").GetProperty("data").GetString()} {data.GetProperty("down").GetBoolean()}",
        };
    }

    /// <summary>Starts a process that waits for its input until the test ends it.</summary>
    private static Process StartProcess() => Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "findstr" : "cat")
    {
        Arguments = OperatingSystem.IsWindows() ? "x" : "",
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        StandardInputEncoding = Encoding.ASCII,
    })!;
}
