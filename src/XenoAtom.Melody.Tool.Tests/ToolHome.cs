// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>A PC that knows one machine, whose System is a fake.</summary>
internal sealed class ToolHome : IAsyncDisposable
{
    private readonly string? _previous = Environment.GetEnvironmentVariable(MelodyHome.Variable);

    private ToolHome(PairedMachine machine, FakeLog log, FakeServices services, FakeDeploy deploy, FakeUpdate update, FakeDisplay display, FakeInput input, FakeStorage storage, FakeSettings settings) =>
        (Machine, Log, Services, Deploy, Update, Display, Input, Storage, Settings) = (machine, log, services, deploy, update, display, input, storage, settings);

    internal PairedMachine Machine { get; }

    internal FakeLog Log { get; }

    internal FakeServices Services { get; }

    internal FakeDeploy Deploy { get; }

    internal FakeUpdate Update { get; }

    internal FakeDisplay Display { get; }

    internal FakeInput Input { get; }

    internal FakeStorage Storage { get; }

    internal FakeSettings Settings { get; }

    /// <summary>Starts a paired machine.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="earlier">What a machine with an older image offers in place of <see cref="Services"/> and <see cref="Settings"/>, or <see langword="null"/>.</param>
    internal static async Task<ToolHome> StartAsync(string name = "test-vm", EarlierServices? earlier = null)
    {
        var log = new FakeLog();
        var services = new FakeServices(log) { Contracts = [new("melody.settings", "1.0", "melody.system", ["change", "propose", "read"]), new(FakeServices.UpdateContract, "1.0", FakeServices.UpdateContract, ["install"])] };
        var deploy = new FakeDeploy();
        var update = new FakeUpdate();
        var display = new FakeDisplay();
        var input = new FakeInput();
        var storage = new FakeStorage();
        var settings = new FakeSettings();
        PairedMachine machine = await PairedMachine.StartAsync(name, [log, deploy, update, display, input, storage, new FakeCrashes(), new FakeDevices(), .. earlier is null ? (object[])[services, settings] : [earlier]]);
        update.Restart = machine.RestartAsync;
        var home = new ToolHome(machine, log, services, deploy, update, display, input, storage, settings);
        Environment.SetEnvironmentVariable(MelodyHome.Variable, machine.Folder);
        new DeviceStore().Save(machine.Known);
        return home;
    }

    /// <summary>Runs a command as the user does.</summary>
    /// <param name="arguments">The command.</param>
    /// <param name="input">What the user writes.</param>
    /// <param name="isTerminal">Whether it is a person at a terminal, and not a script.</param>
    /// <param name="cancellationToken">Ctrl+C.</param>
    internal static Task<(int ExitCode, string Output, string Error)> RunAsync(string[] arguments, string input = "", bool isTerminal = false, CancellationToken cancellationToken = default) =>
        RunAsync(arguments, new StringReader(input), isTerminal, cancellationToken);

    /// <summary>Runs a command with a person whose answers depend on what happens.</summary>
    internal static async Task<(int ExitCode, string Output, string Error)> RunAsync(string[] arguments, TextReader input, bool isTerminal, CancellationToken cancellationToken)
    {
        using StringWriter output = new() { NewLine = "\n" }, error = new() { NewLine = "\n" };
        int exitCode = await MelodyTool.RunAsync(arguments, output, error, cancellationToken, input, isTerminal);
        string text = output.ToString().ReplaceLineEndings("\n").TrimEnd(), errorText = error.ToString().ReplaceLineEndings("\n").TrimEnd();
        Console.WriteLine($"> melody {string.Join(' ', arguments)}\n{text}\n{errorText}\n[{exitCode}]\n");
        return (exitCode, text, errorText);
    }

    public async ValueTask DisposeAsync()
    {
        await Update.Restarted;
        Environment.SetEnvironmentVariable(MelodyHome.Variable, _previous);
        await Machine.DisposeAsync();
    }
}
