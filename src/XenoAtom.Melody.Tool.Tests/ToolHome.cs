// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Remote.Tests;

namespace XenoAtom.Melody.Tool.Tests;

/// <summary>A PC that knows one machine, <c>test-vm</c>, whose System is a fake.</summary>
internal sealed class ToolHome : IAsyncDisposable
{
    private readonly string? _previous = Environment.GetEnvironmentVariable(MelodyHome.Variable);

    private ToolHome(PairedMachine machine, FakeLog log, FakeServices services, FakeDeploy deploy, FakeUpdate update, FakeDisplay display, FakeInput input) =>
        (Machine, Log, Services, Deploy, Update, Display, Input) = (machine, log, services, deploy, update, display, input);

    internal PairedMachine Machine { get; }

    internal FakeLog Log { get; }

    internal FakeServices Services { get; }

    internal FakeDeploy Deploy { get; }

    internal FakeUpdate Update { get; }

    internal FakeDisplay Display { get; }

    internal FakeInput Input { get; }

    internal static async Task<ToolHome> StartAsync()
    {
        var log = new FakeLog();
        var services = new FakeServices(log) { Contracts = [new(FakeServices.UpdateContract, "1.0", FakeServices.UpdateContract, ["install"])] };
        var deploy = new FakeDeploy();
        var update = new FakeUpdate();
        var display = new FakeDisplay();
        var input = new FakeInput();
        PairedMachine machine = await PairedMachine.StartAsync(provide: [log, services, deploy, update, display, input, new FakeCrashes()]);
        update.Restart = machine.RestartAsync;
        var home = new ToolHome(machine, log, services, deploy, update, display, input);
        Environment.SetEnvironmentVariable(MelodyHome.Variable, machine.Folder);
        new DeviceStore().Save(machine.Known);
        return home;
    }

    /// <summary>Runs a command as the user does.</summary>
    /// <param name="arguments">The command.</param>
    /// <param name="input">What the user writes.</param>
    /// <param name="isInteractive">Whether it is a person at a terminal, and not a script.</param>
    /// <param name="cancellationToken">Ctrl+C.</param>
    internal static async Task<(int ExitCode, string Output, string Error)> RunAsync(string[] arguments, string input = "", bool isInteractive = false, CancellationToken cancellationToken = default)
    {
        using StringWriter output = new() { NewLine = "\n" }, error = new() { NewLine = "\n" };
        int exitCode = await MelodyTool.RunAsync(arguments, output, error, cancellationToken, new StringReader(input), isInteractive);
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
