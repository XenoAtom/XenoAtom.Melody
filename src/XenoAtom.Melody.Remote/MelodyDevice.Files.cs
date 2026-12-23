// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote;

/// <summary>A file for a machine.</summary>
internal sealed class RemoteFile
{
    private readonly Func<HttpContent> _open;

    /// <summary>Creates a file from its content.</summary>
    /// <param name="content">The content.</param>
    internal RemoteFile(ReadOnlyMemory<byte> content)
    {
        _open = () => new ReadOnlyMemoryContent(content);
        Length = content.Length;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(content.Span));
    }

    /// <summary>Creates a file that is read while it is sent, for one that is too large for the memory.</summary>
    /// <param name="path">Where it is.</param>
    /// <param name="length">Its length.</param>
    /// <param name="sha256">Its SHA-256. The machine refuses the file when the content has another one.</param>
    internal RemoteFile(string path, long length, string sha256)
    {
        _open = () => new StreamContent(File.OpenRead(path), 128 * 1024);
        Length = length;
        Sha256 = sha256;
    }

    internal long Length { get; }

    /// <summary>Gets its name on the machine.</summary>
    internal string Sha256 { get; init; }

    /// <summary>Opens the content for one request, which disposes it.</summary>
    internal HttpContent Open() => _open();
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
    /// <exception cref="MelodyDeviceException">The machine does not take a file, or the connection breaks again and again.</exception>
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
            // When the cable is pulled after the last byte, nothing else ends the wait for the answer. A slow network has 1 MiB in a second.
            using var time = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            time.CancelAfter(_options.Deadline + TimeSpan.FromSeconds(file.Length / (1024.0 * 1024.0)));
            try
            {
                await _link.SendFileAsync(file, time.Token).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is HttpRequestException || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                if (DeviceLink.FindRefusal(exception) is { } refusal) throw Explain(refusal);
                if (i == MaxAttempts)
                {
                    throw new MelodyDeviceException($"{Name} does not get a file of {file.Length} bytes: {DeviceLink.Describe(exception)}.",
                        "Nothing was changed. 'melody devices' tells whether it answers. Then try again.", exception);
                }
                await Task.Delay(100 * i, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
