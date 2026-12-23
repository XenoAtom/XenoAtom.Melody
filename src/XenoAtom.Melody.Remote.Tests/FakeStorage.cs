// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.Remote.Tests;

/// <summary>The service <c>melody.storage</c> without disks: a test says which ones there are, and sees what would be erased. As the real one, it refuses another disk than the chosen one.</summary>
internal sealed class FakeStorage : IStorage
{
    internal DiskInfo[] Disks { get; set; } = [];

    /// <summary>Gets the disks that were erased, with what was allowed.</summary>
    internal List<(string Disk, PrepareOptions Options)> Prepared { get; } = [];

    /// <summary>Gets or sets what happens between the question and the preparation, or <see langword="null"/>.</summary>
    internal Action? BeforePreparation { get; set; }

    /// <summary>Gets or sets what the preparation throws in its middle, or <see langword="null"/>.</summary>
    internal JsonRpcException? Failure { get; set; }

    public Task<DiskInfo[]> ListDisksAsync(CancellationToken cancellationToken) => Task.FromResult(Disks);

    public async IAsyncEnumerable<DiskInfo[]> WatchDisksAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return Disks;
        await Task.Delay(Timeout.Infinite, cancellationToken);
    }

    public async IAsyncEnumerable<PrepareProgress> PrepareDiskAsync(string disk, PrepareOptions options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        BeforePreparation?.Invoke();
        DiskInfo found = Array.Find(Disks, other => other.Path == disk) ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no disk {disk}.");
        if (options.Id is { } id && id != found.Id) throw new JsonRpcException(StorageErrorCodes.DiskProtected, $"{disk} stays as it is: it is not the disk anymore that was chosen.");
        Prepared.Add((disk, options));
        yield return new PrepareProgress(PrepareSteps.Partitioning, 0);
        await Task.Yield();
        if (Failure is { } failure) throw failure;
        yield return new PrepareProgress(PrepareSteps.Formatting, 0);
        yield return new PrepareProgress(PrepareSteps.Formatting, 50);
        yield return new PrepareProgress(PrepareSteps.Done, 100);
    }
}
