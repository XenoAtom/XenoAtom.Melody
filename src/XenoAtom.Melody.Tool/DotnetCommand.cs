// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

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
        var last = new Queue<string>();
        var errors = new List<string>();
        if (await ChildProgram.RunAsync("dotnet", arguments, folder, OnLine, "Install the .NET SDK.", cancellationToken) == 0) return;
        lock (last) throw new MelodyDeviceException($"{failure}\n{string.Join('\n', errors.Count > 0 ? errors : last.ToList())}", nextStep);

        void OnLine(string line)
        {
            lock (last)
            {
                last.Enqueue(line);
                if (last.Count > MaxLines) last.Dequeue();
                string text = line.Trim();
                if (!text.Contains(": error ", StringComparison.Ordinal)) tell(line);
                // The compiler writes each error twice.
                else if (errors.Count < MaxLines && !errors.Contains(text)) errors.Add(text);
            }
        }
    }
}
