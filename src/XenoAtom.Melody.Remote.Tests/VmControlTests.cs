// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Security;
using System.Text;
using System.Text.Json;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services.Tests;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>A virtual machine whose QEMU is a fake: another process that waits, and a control port of the test.</summary>
[TestClass]
[DoNotParallelize] // There can be one PairedMachine at a time.
public sealed class VmControlTests
{
    private readonly ConcurrentQueue<string> _commands = new();
    private bool _writesPng = true;
    private Action? _onPowerButton, _onReset;
    private Task _untilResetAnswer = Task.CompletedTask;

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
        ScreenCapture capture = await device.CaptureScreenAsync(cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual((4, 2), (capture.Width, capture.Height));
        Assert.AreSequenceEqual(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, capture.Png[..4]);
        _commands.Clear();

        // The pointer goes to the middle of a pixel.
        await device.SendPointerAsync(new PointerInput(PointerAction.Drag, 0, 0) { ToX = 3, ToY = 1, Button = PointerButton.Right });
        Assert.AreSequenceEqual(["abs x 4095, abs y 8191", "btn right True", "abs x 28671, abs y 24575", "btn right False"], _commands);
        _commands.Clear();
        await device.SendPointerAsync(new PointerInput(PointerAction.Scroll, 0, 0) { Steps = -2 });
        Assert.AreSequenceEqual(["abs x 4095, abs y 8191", "btn wheel-up True", "btn wheel-up False", "btn wheel-up True", "btn wheel-up False"], _commands);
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
        Assert.AreSequenceEqual(["screendump png", "abs x 28671, abs y 24575", "btn left True", "btn left False", "btn left True", "btn left False"], _commands);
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

    /// <summary>A real machine has no QEMU, so a virtual one uses the same way. Then an agent finds the same on both.</summary>
    [TestMethod]
    public async Task Melody_UsesItsOwnInput_WhenItAnswers()
    {
        var input = new FakeInput();
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: input);
        await using MockQmpServer qemu = CreateQemu(null);
        await using MelodyDevice device = CreateVm(machine, qemu, Process.GetCurrentProcess());
        Assert.IsNull(await device.SendKeysAsync(["ctrl", "ret"]));
        Assert.IsNull(await device.SendKeysAsync(["Shift+Alt"], KeyAction.Down));
        Assert.IsNull(await device.SendKeysAsync(["Alt"], KeyAction.Up));
        Assert.IsNull(await device.TypeAsync("a\r\nB"));
        AssertCalls("press LeftCtrl+Enter", "keys LeftShift+LeftAlt True", "keys LeftAlt False", "type a\nB");

        // Only the size of the screen comes from QEMU, because this machine has no display.
        Assert.IsNull(await device.SendPointerAsync(new PointerInput(PointerAction.DoubleClick, 0, 0) { Button = PointerButton.Middle }));
        Assert.AreSequenceEqual(["screendump png"], _commands);
        AssertCalls("move 0.125 0.25", "click Middle", "click Middle");
        await device.SendPointerAsync(new PointerInput(PointerAction.Drag, 0, 0) { ToX = 3, ToY = 1 });
        await device.SendPointerAsync(new PointerInput(PointerAction.Down, 3, 0));
        await device.SendPointerAsync(new PointerInput(PointerAction.Scroll, 3, 0) { Steps = -2 });
        AssertCalls("move 0.125 0.25", "button Left True", "move 0.875 0.75", "button Left False", "move 0.875 0.25", "button Left True", "move 0.875 0.25", "scroll 0 -2");

        // The button does not stay down, and nobody tries it again with QEMU.
        input.Failing = "move 0.875";
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.SendPointerAsync(new PointerInput(PointerAction.Drag, 0, 0) { ToX = 3, ToY = 1 }));
        AssertCalls("move 0.125 0.25", "button Left True", "move 0.875 0.75", "button Left False");
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.SendPointerAsync(new PointerInput(PointerAction.Drag, 0, 0) { ToX = 4 }));
        AssertCalls();
        Assert.AreSequenceEqual(["screendump png"], _commands);

        void AssertCalls(params string[] calls)
        {
            CollectionAssert.AreEqual(calls, input.Calls.ToArray());
            input.Calls.Clear();
        }
    }

    [TestMethod]
    public async Task Qemu_DoesIt_WhenMelodyDoesNotAnswer()
    {
        await using PairedMachine machine = await PairedMachine.StartAsync();
        await using MockQmpServer qemu = CreateQemu(null);
        await using MelodyDevice device = CreateVm(machine, qemu, Process.GetCurrentProcess());
        Assert.Contains("melody.input", await device.TypeAsync("a") ?? "");
        ScreenCapture capture = await device.CaptureScreenAsync(cancellationToken: TestContext.CancellationToken);
        Assert.Contains("melody.display", capture.WhyQemu ?? "");
        Assert.IsNull(capture.IsQuiet);

        // A surface is not on the screen that QEMU sees, or only a part of it.
        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.CaptureScreenAsync(surface: 7));
        Assert.Contains("melody.display", error.Message);

        await machine.Server.StopAsync(new CancellationToken(canceled: true));
        Assert.AreEqual("test-vm does not answer.", await device.TypeAsync("a"));
        Assert.AreEqual("test-vm does not answer.", (await device.CaptureScreenAsync(cancellationToken: TestContext.CancellationToken)).WhyQemu);
        error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.CaptureScreenAsync(surface: 7));
        Assert.Contains("does not answer", error.Message);
        Assert.AreEqual(4, _commands.Count);

        // A real machine has nobody else.
        await using var real = new MelodyDevice(machine.Known, machine.Key, new MelodyDeviceOptions { Deadline = TimeSpan.FromSeconds(0.5) });
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => real.CaptureScreenAsync());
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => real.TypeAsync("a"));
    }

    [TestMethod]
    public async Task APictureOfMelody_HasThePixelsOfTheDisplay()
    {
        LinuxOnly.Require();
        var display = new FakeDisplay();
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: display);
        ScreenCapture capture = await machine.Device.CaptureScreenAsync(cancellationToken: TestContext.CancellationToken);
        AssertPicture(null, capture);
        Assert.IsNull(capture.WhyQemu);
        Assert.IsNull(capture.IsQuiet);
        AssertPicture(7, capture = await machine.Device.CaptureScreenAsync(surface: 7, quiet: TimeSpan.FromMilliseconds(250)));
        Assert.IsTrue(capture.IsQuiet);
        display.IsQuiet = false;
        AssertPicture(null, capture = await machine.Device.CaptureScreenAsync(quiet: TimeSpan.FromSeconds(10)));
        Assert.IsFalse(capture.IsQuiet);
        CollectionAssert.AreEqual(new[] { "capture ", "quiet 250 10000", "capture 7", "quiet 10000 10000", "capture " }, display.Calls.ToArray());

        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.CaptureScreenAsync(surface: 8));
        Assert.Contains("There is no surface 8.", error.Message);

        // Half a picture is an error and not a file, and the next one is right.
        display.IsCut = true;
        error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => machine.Device.CaptureScreenAsync());
        Assert.Contains("gives no picture", error.Message);
        display.IsCut = false;
        AssertPicture(null, await machine.Device.CaptureScreenAsync());

        static void AssertPicture(int? surface, ScreenCapture capture)
        {
            Assert.AreEqual((3, 2), (capture.Width, capture.Height));
            // The signature, the header with 25 bytes, and the length and the type of the data.
            using var rows = new System.IO.Compression.ZLibStream(new MemoryStream(capture.Png[41..^16]), System.IO.Compression.CompressionMode.Decompress);
            using var pixels = new MemoryStream();
            rows.CopyTo(pixels);
            byte[] expected = [.. Enumerable.Range(0, 2).SelectMany(y => new byte[] { 0 }.Concat(Enumerable.Range(0, 3).SelectMany(x =>
            {
                (byte red, byte green, byte blue) = FakeDisplay.GetPixel(surface, x, y);
                return new[] { red, green, blue };
            })))];
            CollectionAssert.AreEqual(expected, pixels.ToArray());
        }
    }

    /// <summary>The pictures of all requests together would need more memory than the service has.</summary>
    [TestMethod]
    public async Task APicture_WaitsUntilTheOneBeforeIsSent()
    {
        LinuxOnly.Require();
        const int width = 4000, height = 3000; // More than 24 MB in a PNG file, so most of it waits for the reader.
        var display = new FakeDisplay(width, height);
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: display);
        await using SslStream slow = await machine.ConnectAsync(machine.Key.Certificate);
        await slow.WriteAsync("GET /screen.png HTTP/1.1\r\nHost: melody\r\nConnection: close\r\n\r\n"u8.ToArray());
        byte[] buffer = new byte[64 * 1024];
        long length = await slow.ReadAsync(buffer);
        Assert.StartsWith("HTTP/1.1 200 ", Encoding.ASCII.GetString(buffer, 0, 13));

        Task<ScreenCapture> next = machine.Device.CaptureScreenAsync(surface: 7);
        await Task.Delay(200, TestContext.CancellationToken); // Time for a wrong one. The right one does not depend on it.
        while (await slow.ReadAsync(buffer) is > 0 and int read)
        {
            if (length < width * height) Assert.HasCount(1, display.Calls);
            length += read;
        }
        Assert.IsGreaterThan(width * height * 2, length);
        ScreenCapture capture = await next;
        Assert.AreEqual((width, height), (capture.Width, capture.Height));

        // A PC that goes away in the middle does not keep the others waiting.
        await using (SslStream gone = await machine.ConnectAsync(machine.Key.Certificate))
        {
            await gone.WriteAsync("GET /screen.png HTTP/1.1\r\nHost: melody\r\n\r\n"u8.ToArray());
            await gone.ReadExactlyAsync(buffer);
        }
        await machine.Device.CaptureScreenAsync(surface: 7);
    }

    /// <summary>Melody and QEMU have a keyboard and a pointer each. What one of them holds, the other one cannot release.</summary>
    [TestMethod]
    public async Task AKey_IsReleasedByTheOneThatHasPressedIt()
    {
        var input = new FakeInput();
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: input);
        await using MockQmpServer qemu = CreateQemu(null);
        await using MelodyDevice device = CreateVm(machine, qemu, Process.GetCurrentProcess());
        await device.CaptureScreenAsync(cancellationToken: TestContext.CancellationToken);
        _commands.Clear();

        // QEMU has pressed it, and then Melody answers again.
        input.Answers = false;
        Assert.Contains("The input is gone.", await device.SendKeysAsync(["shift"], KeyAction.Down) ?? "");
        Assert.IsNotNull(await device.SendPointerAsync(new PointerInput(PointerAction.Down, 0, 0)));
        input.Answers = true;
        Assert.IsNull(await device.TypeAsync("a"));
        Assert.AreEqual("QEMU has pressed it.", await device.SendKeysAsync(["shift"], KeyAction.Up));
        Assert.AreEqual("QEMU has pressed it.", await device.SendPointerAsync(new PointerInput(PointerAction.Up, 3, 1)));
        AssertCalls("type a");
        AssertCommands("key shift True", "abs x 4095, abs y 8191", "btn left True", "key shift False", "abs x 28671, abs y 24575", "btn left False");

        // It is released now. Melody releases what another program can have pressed.
        Assert.IsNull(await device.SendKeysAsync(["shift"], KeyAction.Up));
        AssertCalls("keys LeftShift False");

        // Melody has pressed it, and does not answer any more. The other key is QEMU's.
        Assert.IsNull(await device.SendKeysAsync(["ctrl"], KeyAction.Down));
        input.Answers = false;
        MelodyDeviceException error = await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.SendKeysAsync(["ctrl"], KeyAction.Up));
        Assert.Contains("Melody has pressed LeftCtrl", error.Message);
        AssertCommands();
        Assert.IsNotNull(await device.SendKeysAsync(["shift"], KeyAction.Down));
        input.Answers = true;
        Assert.AreEqual("QEMU has pressed it.", await device.SendKeysAsync(["ctrl", "shift"], KeyAction.Up));
        AssertCalls("keys LeftCtrl True", "keys LeftCtrl+LeftShift False");
        AssertCommands("key shift True", "key ctrl False, key shift False");

        // What the service has refused is not pressed.
        input.Failing = "keys LeftAlt";
        await Assert.ThrowsExactlyAsync<JsonRpcException>(() => device.SendKeysAsync(["alt"], KeyAction.Down));
        (input.Failing, input.Answers) = (null, false);
        Assert.IsNotNull(await device.SendKeysAsync(["alt"], KeyAction.Up));
        input.Answers = true;
        AssertCalls("keys LeftAlt True");
        AssertCommands("key alt False");

        // A key is pressed again while its release is not done yet. Melody holds it afterwards.
        await device.SendKeysAsync(["ctrl"], KeyAction.Down);
        var gate = new TaskCompletionSource();
        input.Gate = gate.Task;
        Task<string?> release = device.SendKeysAsync(["ctrl"], KeyAction.Up);
        while (input.Calls.Count < 2) await Task.Delay(10, TestContext.CancellationToken);
        Task<string?> press = device.SendKeysAsync(["ctrl"], KeyAction.Down);
        await Task.Delay(200, TestContext.CancellationToken); // Time for a wrong one. The right one does not depend on it.
        gate.SetResult();
        await Task.WhenAll(release, press);
        input.Answers = false;
        await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => device.SendKeysAsync(["ctrl"], KeyAction.Up));
        input.Answers = true;
        Assert.IsNull(await device.SendKeysAsync(["ctrl"], KeyAction.Up));
        AssertCalls("keys LeftCtrl True", "keys LeftCtrl False", "keys LeftCtrl True", "keys LeftCtrl False");

        // After a reset, nothing is pressed, also when nobody waits for its answer.
        Assert.IsNull(await device.SendKeysAsync(["ctrl"], KeyAction.Down));
        await machine.Server.StopAsync(new CancellationToken(canceled: true));
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken))
        {
            var answer = new TaskCompletionSource();
            _untilResetAnswer = answer.Task;
            Task reset = device.ResetVmAsync(stop.Token);
            while (_commands.IsEmpty) await Task.Delay(20, TestContext.CancellationToken);
            await stop.CancelAsync();
            await Assert.ThrowsAsync<Exception>(() => reset);
            answer.SetResult();
        }
        Assert.AreEqual("test-vm does not answer.", await device.SendKeysAsync(["ctrl"], KeyAction.Up));
        AssertCommands("system_reset", "key ctrl False");

        void AssertCalls(params string[] calls)
        {
            CollectionAssert.AreEqual(calls, input.Calls.ToArray());
            input.Calls.Clear();
        }

        void AssertCommands(params string[] commands)
        {
            CollectionAssert.AreEqual(commands, _commands.ToArray());
            _commands.Clear();
        }
    }

    /// <summary>The names of Melody and those of QEMU are two lists of the same keys.</summary>
    [TestMethod]
    public void EachKey_HasBothNames()
    {
        string[] names = [.. typeof(KeyNames).GetFields().Select(static field => (string)field.GetValue(null)!), "A", "Z", "0", "9", "F1", "F24", "Keypad0", "Keypad9"];
        ScreenKey[] keys = ScreenKey.Parse(names);
        CollectionAssert.AreEqual(names, keys.Select(static key => key.Name).ToArray());
        CollectionAssert.AreEqual(keys, ScreenKey.Parse(keys.Select(static key => key.QemuName)));
        CollectionAssert.AreEqual(new[] { "LeftCtrl", "T", "LeftMeta" }, ScreenKey.Parse(["ctrl+t", "Meta"]).Select(static key => key.Name).ToArray());
        MelodyDeviceException error = Assert.ThrowsExactly<MelodyDeviceException>(() => ScreenKey.Parse(["Ctrl+Hyper"]));
        Assert.Contains("'Hyper'", error.Message);
        Assert.Contains("Ctrl+Shift+T", error.NextStep);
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
        await using MockQmpServer qemu = CreateQemu(process); // Before the machine stops: it could get the port of the machine otherwise, and the PC would call it there.
        await machine.Server.StopAsync(new CancellationToken(canceled: true));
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
        await using MockQmpServer qemu = CreateQemu(process); // Before the machine stops: it could get the port of the machine otherwise, and the PC would call it there.
        await machine.Server.StopAsync(new CancellationToken(canceled: true));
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

    /// <summary>A machine that is reset ends no connection. The PC would only find out with the next call of each contract, which fails then.</summary>
    [TestMethod]
    public async Task AReset_LeavesNoDeadConnection()
    {
        var log = new FakeLog();
        await using PairedMachine machine = await PairedMachine.StartAsync(provide: [new FakeServices(log), log, new Echo()]);
        await using var cable = new Cable(machine.Known.Port);
        _onReset = () =>
        {
            log.Restart(keepsMessages: true);
            cable.ResetMachine();
        };
        await using MockQmpServer qemu = CreateQemu(null);
        await using MelodyDevice device = CreateVm(machine, qemu, Process.GetCurrentProcess(), port: cable.Port);
        IEcho echo = device.Open<IEcho>();
        Assert.AreEqual(3, await echo.CountAsync(3, TestContext.CancellationToken).CountAsync(TestContext.CancellationToken));

        await device.ResetVmAsync(TestContext.CancellationToken);
        Assert.AreEqual(3, await echo.CountAsync(3, TestContext.CancellationToken).CountAsync(TestContext.CancellationToken)); // It is not idempotent, so nobody repeats it on another connection.
        Assert.AreSequenceEqual(["system_reset"], _commands);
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

            (string program, string[] arguments) = GetLongProgram();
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
            await DeleteFolderAsync(folder);
        }
    }

    /// <summary>QEMU goes on without the program that has started it. So the next one has to know it.</summary>
    [TestMethod]
    public async Task AMachineWhoseStartIsCancelled_StaysKnown()
    {
        string folder = Directory.CreateTempSubdirectory("melody-vm-").FullName;
        try
        {
            (string program, string[] arguments) = GetLongProgram();
            var store = new DeviceStore(folder);
            store.Save(new KnownDevice
            {
                Name = "vm", Address = "127.0.0.1", Port = 1, MachineKey = new string('0', 64),
                Vm = new VirtualMachine { ProcessId = int.MaxValue, Started = default, Folder = folder, Program = program, Arguments = arguments },
            });
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
            Task<KnownDevice> start = MelodyDevice.StartVmAsync(store, cancellationToken: cancellation.Token);
            while (!File.Exists(Path.Combine(folder, "qemu.log"))) await Task.Delay(1, TestContext.CancellationToken);
            await cancellation.CancelAsync();
            await ((Task)start).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); // On a busy PC it can have ended before.

            KnownDevice started = store.Find("vm")!;
            Assert.IsTrue(started.IsPossible);
            using Process process = Process.GetProcessById(started.Vm!.ProcessId);
            process.Kill();
            await process.WaitForExitAsync(TestContext.CancellationToken);
        }
        finally
        {
            await DeleteFolderAsync(folder);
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
        await device.CaptureScreenAsync(cancellationToken: TestContext.CancellationToken); // To look changes nothing.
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

    private static MelodyDevice CreateVm(PairedMachine machine, MockQmpServer qemu, Process process, double maxShutdown = 20, int? port = null) => new(machine.Known with
    {
        Port = port ?? machine.Known.Port,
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
                if (command == "system_reset")
                {
                    _onReset?.Invoke();
                    await _untilResetAnswer;
                }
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

    /// <summary>Gets a program that runs for a minute when nobody ends it.</summary>
    private static (string Program, string[] Arguments) GetLongProgram() => OperatingSystem.IsWindows() ? (Path.Combine(Environment.SystemDirectory, "PING.EXE"), ["-n", "60", "127.0.0.1"]) : ("/bin/sleep", ["60"]);

    /// <summary>Deletes the folder in which a process has run. Windows can tell the end of a process a moment before the folder is free.</summary>
    private static async Task DeleteFolderAsync(string folder)
    {
        for (long start = TimeProvider.System.GetTimestamp(); ; await Task.Delay(5))
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (IOException) when (TimeProvider.System.GetElapsedTime(start) < TimeSpan.FromSeconds(5))
            {
            }
        }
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
