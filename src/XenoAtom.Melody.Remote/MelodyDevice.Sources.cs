// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO.Enumeration;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Remote;

public sealed partial class MelodyDevice
{
    /// <summary>The machine takes 16 MiB of sources with one call, and counts whole pages.</summary>
    private const int MaxSourcesSize = 16 * 1024 * 1024, PageSize = 4096;

    /// <summary>What a file takes in a list besides its path: the names of the properties, its SHA-256 and its length.</summary>
    private const int MaxFileEntryLength = 128;

    /// <summary>
    /// Sends the sources of the system to a machine with <c>melody.mode=selfhost</c>, which <see cref="ISelfHost.RebuildAsync"/> compiles. Only what is new or different is sent, and
    /// nothing that a build has written, such as <c>bin</c> and <c>obj</c>. What the folder does not have stays on the machine.
    /// </summary>
    /// <param name="folder">The folder with the sources.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>How many files the machine has written.</returns>
    /// <exception cref="MelodyDeviceException">Somebody else uses the machine, or the folder cannot be read.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer, does not compile its system itself, or does not take a file. Files of an earlier message are written then.</exception>
    public async Task<int> SendSourcesAsync(string folder, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        string[] paths = ReadSources(folder, () => ListSources(folder));
        await ClaimAsync(cancellationToken).ConfigureAwait(false);
        ISelfHost selfHost = Open<ISelfHost>();
        var known = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (DeployedFile file in selfHost.ListFilesAsync(cancellationToken).ConfigureAwait(false)) known[file.Path] = file.Sha256;

        List<(string Path, RemoteFile File)> group = [];
        int count = 0, listLength = 0;
        long size = 0;
        foreach (string fullPath in paths.Order(StringComparer.Ordinal))
        {
            string path = Path.GetRelativePath(folder, fullPath).Replace('\\', '/');
            var file = new RemoteFile(ReadSources(folder, () => File.ReadAllBytes(fullPath)));
            if (known.GetValueOrDefault(path) == file.Sha256) continue;
            int entryLength = MaxFileEntryLength + JsonEncodedText.Encode(path).EncodedUtf8Bytes.Length;
            long pages = (file.Content.Length + PageSize - 1L) / PageSize * PageSize;
            if (group.Count > 0 && (listLength + entryLength > MaxRequestLength || size + pages > MaxSourcesSize))
            {
                await WriteSourcesAsync(selfHost, group, cancellationToken).ConfigureAwait(false);
                group.Clear();
                (listLength, size) = (0, 0);
            }
            group.Add((path, file));
            listLength += entryLength;
            size += pages;
            count++;
        }
        if (group.Count > 0) await WriteSourcesAsync(selfHost, group, cancellationToken).ConfigureAwait(false);
        return count;
    }

    private static string[] ListSources(string folder) =>
    [
        .. new FileSystemEnumerable<string>(folder, static (ref FileSystemEntry entry) => entry.ToFullPath(), new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldIncludePredicate = static (ref FileSystemEntry entry) => !entry.IsDirectory,
            ShouldRecursePredicate = static (ref FileSystemEntry entry) => !GenerationStore.ExcludedSourceDirs.Contains(entry.FileName.ToString()),
        },
    ];

    private static T ReadSources<T>(string folder, Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new MelodyDeviceException($"The sources in '{folder}' cannot be read: {exception.Message}", "Give the folder with the sources of the system.", exception);
        }
    }

    private async Task WriteSourcesAsync(ISelfHost selfHost, List<(string Path, RemoteFile File)> files, CancellationToken cancellationToken)
    {
        DeployedFile[] list = [.. files.Select(static file => new DeployedFile(file.Path, file.File.Sha256, file.File.Content.Length))];
        for (int i = 1; ; i++)
        {
            await SendAsync([.. files.Select(static file => file.File)], cancellationToken).ConfigureAwait(false);
            try
            {
                await selfHost.WriteFilesAsync(list, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.NotFound && i < MaxAttempts)
            {
                // The machine needed the space of a file meanwhile.
            }
        }
    }
}
