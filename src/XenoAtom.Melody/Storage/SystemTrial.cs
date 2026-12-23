// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// The order to start the other copy of the system once: the content of <c>trial.json</c>. It is written before the restart, and
/// deleted when the copy has proved that it works. So who finds it in another copy knows that the trial has failed.
/// </summary>
/// <param name="Copy">The letter of the copy that was ordered.</param>
/// <param name="Generation">The generation of System in its image, when it is known.</param>
/// <param name="Time">When it was ordered.</param>
public sealed record SystemTrial(char Copy, string? Generation, DateTimeOffset Time)
{
    /// <summary>The name of the file in <c>/melody/bin</c>, the directory that both copies use.</summary>
    public const string FileName = "trial.json";

    /// <summary>Gets whether another copy has started after this trial, which is the last one.</summary>
    public bool Failed { get; init; }

    /// <summary>
    /// Gets whether the copy only counts as working after the PC has confirmed that it reaches it: System tells PID 1 that it works only then. So an image whose network does not work goes back
    /// like one that crashes.
    /// </summary>
    public bool WaitForPc { get; init; }

    /// <summary>
    /// Reads the last trial.
    /// </summary>
    /// <param name="folder">The directory with the file.</param>
    /// <returns>The trial, or <see langword="null"/> when there is none, or when the file is damaged.</returns>
    public static SystemTrial? Load(string folder)
    {
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path)) return null;
        try
        {
            using var file = SecureDirectory.OpenReadPath(path);
            var content = new byte[4096];
            int length = file.ReadAtLeast(content, content.Length, throwOnEndOfStream: false);
            SystemTrial? trial = JsonSerializer.Deserialize(content.AsSpan(0, length), SystemImageJsonContext.Default.SystemTrial);
            return trial is not null && SystemDiskLayout.IsCopy(trial.Copy) ? trial : null;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException or LinuxException)
        {
            return null;
        }
    }

    /// <summary>
    /// Writes the file. After a power cut, it has the old or the new content.
    /// </summary>
    /// <param name="folder">The directory with the file.</param>
    /// <exception cref="IOException">The file cannot be written.</exception>
    public void Save(string folder)
    {
        using var directory = new SecureDirectory(folder);
        directory.WriteAtomically(FileName, JsonSerializer.SerializeToUtf8Bytes(this, SystemImageJsonContext.Default.SystemTrial));
    }

    /// <summary>
    /// Deletes the file, if it exists.
    /// </summary>
    /// <param name="folder">The directory with the file.</param>
    /// <exception cref="IOException">The file cannot be deleted.</exception>
    public static void Delete(string folder)
    {
        if (!File.Exists(Path.Combine(folder, FileName))) return;
        using var directory = new SecureDirectory(folder);
        File.Delete(Path.Combine(directory.AccessPath, FileName));
        directory.Flush();
    }
}
