// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>Builds System from the sources of Melody.</summary>
internal static class SystemBuild
{
    private const int MaxLines = 20;

    /// <summary>Builds System and the services of the image with the builder command <c>generation</c>.</summary>
    /// <param name="folder">A folder in the sources.</param>
    /// <param name="tell">Gets each line that the build writes, except its errors, which are in the exception.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    /// <returns>The folder to deploy.</returns>
    /// <exception cref="MelodyDeviceException">There are no sources, or the build has failed.</exception>
    public static async Task<string> RunAsync(string folder, Action<string> tell, CancellationToken cancellationToken)
    {
        string root = FindRoot(folder) ?? throw new MelodyDeviceException($"The folder '{folder}' is not in the sources of Melody.", "Go there, or give the output of the builder command 'generation'.");
        string output = Path.Combine(root, "out", "deploy");
        // The builder has a folder of its own here: the one that runs the machine locks its files on Windows.
        string[] arguments = ["run", "--project", Path.Combine(root, "src", "XenoAtom.Melody.Builder"), "-c", "Release", "--no-launch-profile", "--artifacts-path", Path.Combine(root, "out", "deploy-builder"), "--", "generation", "--out", output];
        var last = new Queue<string>();
        var errors = new List<string>();
        if (await ChildProgram.RunAsync("dotnet", arguments, root, OnLine, "Install the .NET SDK.", cancellationToken) == 0) return output;
        lock (last) throw new MelodyDeviceException($"System was not built. The machine runs as before.\n{string.Join('\n', errors.Count > 0 ? errors : last.ToList())}", "Correct the errors, and deploy it again.");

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

    private static string? FindRoot(string folder)
    {
        for (string? current = Path.GetFullPath(folder); current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(Path.Combine(current, "substrate.lock.json")) && Directory.Exists(Path.Combine(current, "src", "XenoAtom.Melody.Builder"))) return current;
        }
        return null;
    }
}
