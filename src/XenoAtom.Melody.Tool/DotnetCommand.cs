// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>Runs <c>dotnet</c> for a command of the tool.</summary>
internal static class DotnetCommand
{
    private const int MaxLines = 20;

    /// <summary>Runs it, and waits for its end.</summary>
    /// <param name="folder">The folder in which it runs.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="tell">Gets each line that it writes, except its errors, which are in the exception.</param>
    /// <param name="failure">What has not worked when it fails.</param>
    /// <param name="nextStep">What to do then.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <exception cref="MelodyDeviceException">It does not start, or it has failed.</exception>
    public static async Task RunAsync(string folder, string[] arguments, Action<string> tell, string failure, string nextStep, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = folder,
            RedirectStandardInput = true, // The one of an MCP server belongs to its client.
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // With this variable, a new node of MSBuild gets the pipes below. It stays after the build, so they would never end.
        start.Environment.Remove("MSBUILDENSURESTDOUTFORTASKPROCESSES");
        // It would be a child of this command and end with it, in the middle of the builds of others.
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";

        using var process = new Process { StartInfo = start };
        var last = new Queue<string>();
        var errors = new List<string>();
        process.OutputDataReceived += OnLine;
        process.ErrorDataReceived += OnLine;
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new MelodyDeviceException($"The program 'dotnet' does not start: {exception.Message}", "Install the .NET SDK.", exception);
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode == 0) return;
        lock (last) throw new MelodyDeviceException($"{failure}\n{string.Join('\n', errors.Count > 0 ? errors : last.ToList())}", nextStep);

        void OnLine(object sender, DataReceivedEventArgs line)
        {
            if (string.IsNullOrWhiteSpace(line.Data)) return;
            lock (last)
            {
                last.Enqueue(line.Data);
                if (last.Count > MaxLines) last.Dequeue();
                string text = line.Data.Trim();
                if (!text.Contains(": error ", StringComparison.Ordinal)) tell(line.Data);
                // The compiler writes each error twice.
                else if (errors.Count < MaxLines && !errors.Contains(text)) errors.Add(text);
            }
        }
    }
}
