// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;

namespace XenoAtom.Melody.StorageService.Tests;

/// <summary>The service <c>melody.devices</c>, with the disks that a test gives to it.</summary>
internal sealed class FakeDevices : IDevices
{
    private readonly Watched<DeviceEntry[]> _entries = new([]);
    private int _count;

    internal DeviceEntry[] Entries { set => _entries.Value = value; }

    /// <summary>Gets or sets why it does not answer.</summary>
    internal JsonRpcException? Failure { get; set; }

    /// <summary>Gets how often it was asked.</summary>
    internal int Count => Volatile.Read(ref _count);

    public IAsyncEnumerable<DeviceEntry> ListAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public async IAsyncEnumerable<DeviceEntry[]> WatchAsync(string subsystem, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Assert.AreEqual("block", subsystem);
        Interlocked.Increment(ref _count);
        if (Failure is { } failure) throw failure;
        await foreach (DeviceEntry[] entries in _entries.WatchAsync(cancellationToken)) yield return entries;
    }
}
