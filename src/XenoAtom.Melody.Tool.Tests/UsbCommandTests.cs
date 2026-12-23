// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>How <c>melody usb</c> pairs a machine and calls the builder, with a small program in its place: the image has only the pairing.</summary>
[TestClass]
[DoNotParallelize] // The folder of the user is an environment variable.
public sealed class UsbCommandTests
{
    private readonly FakeSources _sources = new("""
        if (args[0] != "usb") return 2;
        if (File.Exists("fail")) { Console.Error.WriteLine("The image has a mistake."); return 1; }
        File.Copy(Get("--pairing"), Get("--disk"));
        Console.WriteLine($"Built for {Get("--out")}.");
        return 0;
        string Get(string option) => args[Array.IndexOf(args, option) + 1];
        """);

    private readonly string _home = Directory.CreateTempSubdirectory("melody-usb-").FullName;
    private readonly string? _previous = Environment.GetEnvironmentVariable(MelodyHome.Variable);

    public required TestContext TestContext { get; init; }

    private string Image => Path.Combine(_sources.Root, "out", "usb-x64", "melody-lab-pc.img");

    [TestInitialize]
    public void Initialize() => Environment.SetEnvironmentVariable(MelodyHome.Variable, _home);

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable(MelodyHome.Variable, _previous);
        _sources.Dispose();
        Directory.Delete(_home, recursive: true);
    }

    [TestMethod]
    [Timeout(120_000, CooperativeCancellation = true)]
    public async Task AStick_HasThePairing_AndThePcKnowsTheMachine()
    {
        // Nothing was built in these sources before.
        Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(Image)));
        (string output, string told) = await RunAsync("lab-pc");
        Assert.StartsWith(Image, output);
        Assert.Contains("It has the key of lab-pc. Delete the file when the stick is written.", output);
        Assert.Contains("Built for ", told);

        PairingFile pairing = PairingFile.Parse(File.ReadAllBytes(Image));
        using PcKey key = PcKey.LoadOrCreate();
        Assert.AreEqual(("lab-pc", key.Hash), (pairing.Name, pairing.PcKey));
        KnownDevice known = new DeviceStore().Find("lab-pc")!;
        Assert.AreEqual(pairing.GetMachineKeyHash(), known.MachineKey);
        Assert.AreEqual(($"melody-{known.MachineKey[..8]}.local", KnownDevice.DefaultPort, null), (known.Address, known.Port, known.Vm));
        AssertNoRest();

        // Without the option, neither the machine nor its image is lost. A build that fails loses neither with the option.
        byte[] image = File.ReadAllBytes(Image);
        Assert.Contains("knows a machine 'lab-pc' already", (await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => RunAsync("lab-pc"))).Message);
        new DeviceStore().Remove("lab-pc");
        Assert.Contains("exists already", (await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => RunAsync("lab-pc"))).Message);
        new DeviceStore().Save(known);
        File.WriteAllText(Path.Combine(_sources.Root, "fail"), "");
        Assert.Contains("The image has a mistake.", (await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => RunAsync("lab-pc", replaces: true))).Message);
        Assert.AreSequenceEqual(image, File.ReadAllBytes(Image));
        Assert.AreEqual(known, new DeviceStore().Find("lab-pc"));
        AssertNoRest();

        File.Delete(Path.Combine(_sources.Root, "fail"));
        File.WriteAllText($"{Image}.new", "The rest of a build that was ended.");
        (output, _) = await RunAsync("lab-pc", replaces: true, isJson: true);
        JsonElement stick = JsonElement.Parse(output);
        Assert.AreEqual(("lab-pc", Image, new FileInfo(Image).Length), (stick.GetProperty("device").GetString(), stick.GetProperty("file").GetString(), stick.GetProperty("size").GetInt64()));
        string newKey = PairingFile.Parse(File.ReadAllBytes(Image)).GetMachineKeyHash();
        Assert.AreNotEqual(known.MachineKey, newKey);
        Assert.AreEqual(newKey, new DeviceStore().Find("lab-pc")!.MachineKey);

        // The key is nowhere else.
        void AssertNoRest() => Assert.IsEmpty([.. Directory.GetFiles(_home, "usb-*"), .. Directory.GetFiles(Path.GetDirectoryName(Image)!, "*.new")]);
    }

    [TestMethod]
    public async Task ANameThatIsNotPossible_IsRefusedBeforeTheBuild()
    {
        Assert.Contains("needs a name", (await Assert.ThrowsExactlyAsync<MelodyDeviceException>(() => RunAsync(null))).Message);
        Assert.Contains("is not the name of a machine", (await Assert.ThrowsExactlyAsync<ArgumentException>(() => RunAsync("Lab PC"))).Message);
        Assert.IsEmpty(new DeviceStore().List());
        (int exitCode, _, string error) = await ToolHome.RunAsync(["usb"]);
        Assert.AreEqual(1, exitCode);
        Assert.Contains("--name lab-pc", error);
    }

    private async Task<(string Output, string Told)> RunAsync(string? name, bool replaces = false, bool isJson = false)
    {
        using StringWriter output = new(), told = new();
        await using var run = new ToolRun(output, told, answers: null, new ToolOptions { IsJson = isJson }, TestContext.CancellationToken);
        Assert.AreEqual(0, await UsbCommand.RunAsync(run, _sources.Root, name, replaces));
        return (output.ToString(), told.ToString());
    }
}
