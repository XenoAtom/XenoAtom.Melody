// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>A diagnostic port that is open.</summary>
/// <param name="Device">The machine.</param>
/// <param name="Service">The service.</param>
/// <param name="DiagnosticPort">The value for the option <c>--diagnostic-port</c> of a tool.</param>
internal sealed record OpenPort(string Device, string Service, string DiagnosticPort);

/// <summary>The command <c>melody diagnostics</c>.</summary>
internal static class DiagnosticsCommand
{
    /// <summary>Opens the diagnostic port of a service, and keeps it open until Ctrl+C.</summary>
    /// <param name="run">The run of the command.</param>
    /// <param name="service">The id of the service.</param>
    /// <param name="canRestart">Whether a service of the image starts again without a question.</param>
    /// <param name="person">Reads what the person at the terminal answers, or <see langword="null"/> when nobody can.</param>
    public static async Task<int> RunAsync(ToolRun run, string service, bool canRestart, TextReader? person)
    {
        MelodyDevice device = await run.ConnectAsync();
        if (!canRestart && person is not null && !run.Options.IsJson && !await device.HasDiagnosticsAsync(service, run.CancellationToken))
        {
            run.Tell($"{service} runs without diagnostics, as every service of the image does. It has to start again with them: its callers wait meanwhile, and it loses what it only has in memory.\nStart it again? [y/N]");
            // A terminal does not know the token, so the wait ends without the reader.
            string? answer = await Task.Run(person.ReadLine).WaitAsync(run.CancellationToken);
            if (answer?.Trim().ToLowerInvariant() is not ("y" or "yes"))
            {
                run.Tell("Nothing was changed.");
                return 1;
            }
            canRestart = true;
        }
        if (await device.EnsureDiagnosticsAsync(service, canRestart, run.CancellationToken)) run.Tell($"{service} has started again. It keeps its diagnostics until its next start: 'melody services restart {service}' ends them.");

        await using DiagnosticPort port = device.OpenDiagnosticPort(service, onError: error => run.WriteError(new ToolError(error.Message, error.NextStep)));
        string option = port.ToolOption.Contains(' ') ? $"\"{port.ToolOption}\"" : port.ToolOption;
        run.Write(new OpenPort(device.Name, service, port.ToolOption), ToolJson.Lines.OpenPort, open => $"""
            The diagnostic port of {open.Service} on {open.Device} is open on this PC. Ctrl+C closes it.
              dotnet-trace collect --diagnostic-port {option}
              dotnet-counters monitor --diagnostic-port {option}
            """);
        await Task.Delay(Timeout.Infinite, run.CancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return 0;
    }
}
