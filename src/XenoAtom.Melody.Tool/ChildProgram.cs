// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>Runs another program of this PC.</summary>
internal static class ChildProgram
{
    /// <summary>Runs a program without a shell, and waits for its end.</summary>
    /// <param name="program">Its name or its path.</param>
    /// <param name="arguments">Its arguments. Each one arrives as it is.</param>
    /// <param name="folder">Where it runs.</param>
    /// <param name="onLine">Gets each line that is not empty, of its output and of its errors. Two threads can call it at the same time.</param>
    /// <param name="help">What to do when it does not start.</param>
    /// <param name="cancellationToken">Ends the program, with all that it has started.</param>
    /// <returns>Its exit code.</returns>
    /// <exception cref="MelodyDeviceException">It does not start.</exception>
    public static async Task<int> RunAsync(string program, IEnumerable<string> arguments, string folder, Action<string> onLine, string help, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(program, arguments)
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
        process.OutputDataReceived += OnLine;
        process.ErrorDataReceived += OnLine;
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception exception)
        {
            throw new MelodyDeviceException($"The program '{program}' does not start: {exception.Message}", help, exception);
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
        return process.ExitCode;

        void OnLine(object sender, DataReceivedEventArgs line)
        {
            if (!string.IsNullOrWhiteSpace(line.Data)) onLine(line.Data);
        }
    }
}
