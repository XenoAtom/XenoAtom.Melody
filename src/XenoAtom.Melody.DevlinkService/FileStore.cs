// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.DevlinkService;

/// <summary>
/// The files that the PC has sent, by their SHA-256, in the state directory of the service. A file is there completely or not at all. When the space is used up, the files that nobody has used for the
/// longest time disappear.
/// </summary>
/// <remarks>Every thread can use it. Its methods can take long, so they do not belong on the loop.</remarks>
internal sealed class FileStore
{
    /// <summary>The largest file.</summary>
    internal const long MaxFileLength = 1L << 30;

    /// <summary>The most that all files can have. On a small disk it is less: half of what is free without them.</summary>
    internal const long MaxTotalLength = 4L << 30;

    /// <summary>A file that was used since then can be part of a deployment that runs.</summary>
    internal static readonly TimeSpan KeepTime = TimeSpan.FromMinutes(10);

    private readonly TimeProvider _time;
    private readonly string _files, _incoming;
    private readonly long _maxTotalLength;
    private readonly Func<long> _getFreeSpace;
    private readonly Lock _gate = new();

    // The file that was used last is at the end.
    private readonly LinkedList<StoredFile> _order = [];
    private readonly Dictionary<string, LinkedListNode<StoredFile>> _byHash = [];
    private long _totalLength;

    // Of the files that arrive now: all their bytes, and those that are on the disk already.
    private long _reservedLength, _arrivedLength;

    private sealed record StoredFile(string Hash, long Length)
    {
        /// <summary>Gets when it was used, or <see langword="null"/> when that was long before this process.</summary>
        internal long? Used { get; init; }
    }

    /// <summary>Opens the store, and deletes what an earlier process did not complete.</summary>
    /// <param name="folder">The state directory.</param>
    /// <param name="time">The clock.</param>
    /// <param name="maxTotalLength">The most that all files can have.</param>
    /// <param name="getFreeSpace">Gets how many bytes the disk has left, or <see langword="null"/> to ask it.</param>
    internal FileStore(string folder, TimeProvider time, long maxTotalLength = MaxTotalLength, Func<long>? getFreeSpace = null)
    {
        _time = time;
        _maxTotalLength = maxTotalLength;
        _files = Path.Combine(folder, "files");
        _incoming = Path.Combine(folder, "incoming");
        _getFreeSpace = getFreeSpace ?? (() => new DriveInfo(folder).AvailableFreeSpace);
        if (Directory.Exists(_incoming)) Directory.Delete(_incoming, recursive: true);
        Directory.CreateDirectory(_incoming);
        foreach (FileInfo file in Directory.CreateDirectory(_files).EnumerateFiles().OrderBy(static file => file.LastWriteTimeUtc))
        {
            // A file can be a little younger than now, because the clock was corrected.
            TimeSpan age = (time.GetUtcNow().UtcDateTime - file.LastWriteTimeUtc).Duration();
            _byHash.Add(file.Name, _order.AddLast(new StoredFile(file.Name, file.Length) { Used = age < KeepTime ? time.GetTimestamp() : null }));
            _totalLength += file.Length;
        }
    }

    /// <summary>Tells which files are not there. The others count as used.</summary>
    /// <param name="hashes">The SHA-256 of each file.</param>
    /// <exception cref="JsonRpcException">One of them is not a SHA-256.</exception>
    internal string[] GetMissing(string[] hashes)
    {
        foreach (string hash in hashes) Verify(hash);
        return [.. hashes.Distinct().Where(hash => !TryUse(hash))];
    }

    /// <summary>Opens a file, only to read.</summary>
    /// <exception cref="JsonRpcException">The file is not there.</exception>
    internal OwnedFd Open(string hash)
    {
        Verify(hash);
        LinuxError error = LinuxError.NoSuchFileOrDirectory;
        if (TryUse(hash))
        {
            LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(GetPath(hash)), OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec));
            if (opened.TryGetValue(out OwnedFd? file)) return file;
            error = opened.Error;
        }
        throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"The machine does not have the file {hash} ({error}). Send it again with PUT /files/{hash}.");
    }

    /// <summary>Stores a file, if its content is right. A file that is there already, because the PC got no answer the first time, is only checked and needs no space.</summary>
    /// <param name="hash">The SHA-256 that the content has to have.</param>
    /// <param name="content">The content.</param>
    /// <param name="length">Its length.</param>
    /// <param name="cancellationToken">Ends it without a file.</param>
    /// <exception cref="InvalidDataException">The content has another SHA-256.</exception>
    /// <exception cref="IOException">There is no space, or the content has ended too early.</exception>
    internal async Task StoreAsync(string hash, Stream content, long length, CancellationToken cancellationToken)
    {
        if (TryUse(hash))
        {
            await CopyAsync(hash, content, length, static _ => { }, cancellationToken).ConfigureAwait(false);
            return;
        }

        Reserve(length);
        string path = Path.Combine(_incoming, Guid.NewGuid().ToString("N"));
        long arrived = 0;
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 0))
            {
                await CopyAsync(hash, content, length, part =>
                {
                    lock (_gate) _arrivedLength += part.Length;
                    arrived += part.Length;
                    file.Write(part.Span);
                }, cancellationToken).ConfigureAwait(false);
                file.Flush(flushToDisk: true); // Otherwise a power failure could leave the name without the content.
            }

            lock (_gate)
            {
                File.Move(path, GetPath(hash), overwrite: true);
                if (_byHash.TryGetValue(hash, out LinkedListNode<StoredFile>? previous)) Forget(previous);
                _byHash.Add(hash, _order.AddLast(new StoredFile(hash, length) { Used = _time.GetTimestamp() }));
                _totalLength += length;
            }
        }
        finally
        {
            File.Delete(path);
            lock (_gate)
            {
                _reservedLength -= length;
                _arrivedLength -= arrived;
            }
        }
    }

    /// <summary>Reads a content to its end, and checks its length and its SHA-256.</summary>
    private static async Task CopyAsync(string hash, Stream content, long length, Action<ReadOnlyMemory<byte>> write, CancellationToken cancellationToken)
    {
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            long received = 0;
            while (await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false) is > 0 and int read)
            {
                received += read;
                if (received > length) throw new InvalidDataException($"The file has more than the {length} bytes that the request has announced.");
                sha256.AppendData(buffer, 0, read);
                write(buffer.AsMemory(0, read));
            }
            if (received < length) throw new IOException($"The content has ended after {received} of {length} bytes. Send the file again.");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        string actual = Convert.ToHexStringLower(sha256.GetHashAndReset());
        if (actual != hash) throw new InvalidDataException($"The content has the SHA-256 {actual}, and not {hash}. It was changed while it was read or sent. Send the file again.");
    }

    private static void Verify(string hash)
    {
        if (!PublicKeyHash.IsValid(hash)) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, $"'{hash}' is not a SHA-256: 64 hexadecimal digits in lower case.");
    }

    private string GetPath(string hash) => Path.Combine(_files, hash);

    private bool TryUse(string hash)
    {
        lock (_gate)
        {
            if (!_byHash.TryGetValue(hash, out LinkedListNode<StoredFile>? node)) return false;
            _order.Remove(node);
            _byHash[hash] = _order.AddLast(node.Value with { Used = _time.GetTimestamp() });
        }
        try
        {
            File.SetLastWriteTimeUtc(GetPath(hash), _time.GetUtcNow().UtcDateTime); // The order for the next process.
        }
        catch (IOException)
        {
            // Another thread needed the space.
        }
        return true;
    }

    private void Reserve(long length)
    {
        lock (_gate)
        {
            long free = _getFreeSpace();
            while (true)
            {
                // The free space already lacks what is stored and what has arrived.
                long limit = Math.Min(_maxTotalLength, (_totalLength + _arrivedLength + free) / 2);
                if (_totalLength + _reservedLength + length <= limit) break;
                LinkedListNode<StoredFile>? oldest = _order.First;
                if (oldest is null || (oldest.Value.Used is { } used && _time.GetElapsedTime(used) < KeepTime))
                {
                    throw new IOException($"The machine has no space for a file of {length} bytes: it keeps at most {limit} bytes of sent files, and those of the last {KeepTime.TotalMinutes:0} minutes. " +
                        "Try it again later, or give the machine a larger disk.");
                }
                File.Delete(GetPath(oldest.Value.Hash));
                free += oldest.Value.Length;
                Forget(oldest);
            }
            _reservedLength += length;
        }
    }

    private void Forget(LinkedListNode<StoredFile> file)
    {
        _order.Remove(file);
        _byHash.Remove(file.Value.Hash);
        _totalLength -= file.Value.Length;
    }
}
