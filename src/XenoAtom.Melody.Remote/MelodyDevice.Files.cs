// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>A file for a machine.</summary>
/// <param name="content">Its content.</param>
internal sealed class RemoteFile(ReadOnlyMemory<byte> content)
{
    internal ReadOnlyMemory<byte> Content => content;

    /// <summary>Gets its name on the machine.</summary>
    internal string Sha256 { get; init; } = Convert.ToHexStringLower(SHA256.HashData(content.Span));
}

public sealed partial class MelodyDevice
{
    /// <summary>How many hashes fit into one message.</summary>
    private const int MaxHashes = 500;

    /// <summary>How often a file is sent when the connection breaks.</summary>
    private const int MaxAttempts = 3;

    /// <summary>Sends the files that the machine does not have yet.</summary>
    /// <returns>How many it has got.</returns>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    /// <exception cref="HttpRequestException">The connection breaks again and again.</exception>
    /// <exception cref="MelodyDeviceException">The machine does not take a file.</exception>
    internal async Task<int> SendAsync(IReadOnlyCollection<RemoteFile> files, CancellationToken cancellationToken)
    {
        Dictionary<string, RemoteFile> byHash = [];
        foreach (RemoteFile file in files) byHash[file.Sha256] = file;
        IDevlink devlink = Open<IDevlink>();
        int count = 0;
        foreach (string[] hashes in byHash.Keys.Chunk(MaxHashes))
        {
            await Parallel.ForEachAsync(await devlink.GetMissingFilesAsync(hashes, cancellationToken).ConfigureAwait(false), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellationToken },
                async (hash, cancellationToken) =>
                {
                    await SendAsync(byHash[hash], cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref count);
                }).ConfigureAwait(false);
        }
        return count;
    }

    /// <summary>Sends a file, whether the machine has it or not.</summary>
    internal async Task SendAsync(RemoteFile file, CancellationToken cancellationToken)
    {
        for (int i = 1; ; i++)
        {
            try
            {
                await _link.SendFileAsync(file.Sha256, file.Content, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (HttpRequestException) when (i < MaxAttempts)
            {
                await Task.Delay(100 * i, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
